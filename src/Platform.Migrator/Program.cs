using System.Diagnostics;
using Platform.Infrastructure.Local;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Observability;
using Platform.Infrastructure.Integration;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

var correlationId = Guid.NewGuid().ToString("N");
using var activity = Activity.Current is null ? new Activity("crm-migrate.migration").SetIdFormat(ActivityIdFormat.W3C).Start() : null;
if (args.FirstOrDefault() == "--receiver-trust-witness")
    return await ReceiverTrustWitnessCommand.RunAsync(args,Guid.ParseExact(correlationId,"N"),CancellationToken.None);
if (args.FirstOrDefault() is "--receiver-trust" or "--installation-policy" &&
    Environment.GetEnvironmentVariable("ConnectionStrings__ReceiverTrustWitness") is not null)
{
    ProcessDiagnostic.Write(Console.Error,"crm-migrate","receiver_trust_witness_failed",correlationId,
        reasonToken:"RECEIVER_TRUST_WITNESS_REQUIRED");
    return 1;
}
if (args.FirstOrDefault() == "--membership-cancel-revoke")
{
    try
    {
        if (args.Length!=4 || !Guid.TryParseExact(args[1],"D",out var stream) || !Guid.TryParseExact(args[2],"D",out var tenant) ||
            !Guid.TryParseExact(args[3],"D",out var claim) || claim==Guid.Empty) throw new ArgumentException();
        correlationId=claim.ToString("N");
        var crm=new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform")).ConnectionString);
        var witness=new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__MembershipWitness")).ConnectionString);
        if (crm.SslMode!=SslMode.VerifyFull || witness.SslMode!=SslMode.VerifyFull ||
            (string.Equals(crm.Host,witness.Host,StringComparison.OrdinalIgnoreCase) && crm.Port==witness.Port)) throw new ArgumentException();
        var status=await MembershipRevokeCancellation.CancelAsync(crm.ConnectionString,witness.ConnectionString,stream,tenant,claim,default);
        if (status==MembershipCancellationStatus.Cancelled)
        {
            ProcessDiagnostic.Write(Console.Out,"crm-migrate","membership_revoke_cancelled",correlationId,status:"cancelled");
            return 0;
        }
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","membership_revoke_cancel_unresolved",correlationId,
            reasonToken:status switch {
                MembershipCancellationStatus.ReceiptExists=>"MEMBERSHIP_REVOKE_RECEIPT_EXISTS",
                MembershipCancellationStatus.WitnessConfirmed=>"MEMBERSHIP_REVOKE_ALREADY_CONFIRMED",
                _=>"MEMBERSHIP_CANCEL_UNVERIFIED" });
        return 1;
    }
    catch
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","membership_revoke_cancel_unresolved",correlationId,reasonToken:"MEMBERSHIP_CANCEL_UNVERIFIED");
        return 1;
    }
}
if (args.FirstOrDefault() == "--membership-baseline")
{
    try
    {
        if (args.Length != 4 || args[1] is not ("enroll" or "verify" or "reconcile") ||
            !Guid.TryParseExact(args[2], "D", out var tenant) || !Guid.TryParseExact(args[3], "D", out var stream))
            throw new ArgumentException();
        var crm = DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        var witness = DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__MembershipWitness"));
        var localProfile = new NpgsqlConnectionStringBuilder(crm.ConnectionString);
        var externalProfile = new NpgsqlConnectionStringBuilder(witness.ConnectionString);
        if (localProfile.SslMode != SslMode.VerifyFull || externalProfile.SslMode != SslMode.VerifyFull ||
            (string.Equals(localProfile.Host, externalProfile.Host, StringComparison.OrdinalIgnoreCase) &&
             localProfile.Port == externalProfile.Port))
            throw new ArgumentException();
        if (args[1] == "reconcile")
        {
            if (await MembershipHistory.ReconcileAsync(crm.ConnectionString, witness.ConnectionString, tenant, stream,
                    CancellationToken.None) is null) throw new InvalidOperationException();
            ProcessDiagnostic.Write(Console.Out, "crm-migrate", "membership_history_reconciled", correlationId, status:"verified");
            return 0;
        }
        if (!await MembershipBaseline.CheckAsync(crm.ConnectionString, witness.ConnectionString, tenant, stream,
                args[1] == "enroll", CancellationToken.None))
            throw new InvalidOperationException();
        ProcessDiagnostic.Write(Console.Out, "crm-migrate", "membership_baseline_verified", correlationId, status:"verified");
        return 0;
    }
    catch
    {
        ProcessDiagnostic.Write(Console.Error, "crm-migrate", "membership_baseline_failed", correlationId,
            reasonToken:args.ElementAtOrDefault(1) == "reconcile" ? "MEMBERSHIP_HISTORY_UNVERIFIED" : "MEMBERSHIP_BASELINE_UNVERIFIED");
        return 1;
    }
}
if (args.FirstOrDefault()=="--bind-prepared-issuer-clients")
{
    try
    {
        if (args.Length!=6 || !long.TryParse(args[5],out var claim) || claim<=0) throw new ArgumentException();
        var options=DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        await using var connection=new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        if (!await PreparedIssuerBindings.RegisterAsync(connection,Guid.ParseExact(args[1],"D"),Guid.ParseExact(args[2],"D"),
            Guid.ParseExact(args[3],"D"),Guid.ParseExact(args[4],"D"),claim,Guid.ParseExact(correlationId,"N"),CancellationToken.None))
            throw new InvalidOperationException();
        ProcessDiagnostic.Write(Console.Out,"crm-migrate","prepared_issuer_bindings_recorded",correlationId,status:"recorded");
        return 0;
    }
    catch (Exception error)
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","prepared_issuer_bindings_failed",correlationId,
            reasonToken:error is BootstrapProcessingException { Reason:"INSTALL_COMMIT_UNKNOWN" } ? "INSTALL_COMMIT_UNKNOWN" : "INSTALL_ISSUER_BINDING_UNAVAILABLE");
        return 1;
    }
}
if (args.Length==2 && args[0]=="--issuer-binding")
{
    byte[]? bytes=null;
    try
    {
        var path=args[1];
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) || new FileInfo(path).LinkTarget is not null ||
            (File.GetUnixFileMode(path)&(UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0 ||
            (File.GetUnixFileMode(Path.GetDirectoryName(path)!)&(UnixFileMode.GroupWrite|UnixFileMode.OtherWrite))!=0 || new FileInfo(path).Length is <1 or >16384) throw new ArgumentException();
        bytes=await File.ReadAllBytesAsync(path); if (bytes.Length is <1 or >16384) throw new ArgumentException();
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions { MaxDepth=4,AllowDuplicateProperties=false }); var root=document.RootElement;
        string[] fields=["tenant","installation","generation","issuer","clientId","audience","adminOrigin","realm","clientUuid"];
        if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=fields.Length || root.EnumerateObject().Any(p => !fields.Contains(p.Name,StringComparer.Ordinal))) throw new ArgumentException();
        string Text(string name) => root.GetProperty(name).ValueKind==JsonValueKind.String ? root.GetProperty(name).GetString() ?? throw new ArgumentException() : throw new ArgumentException();
        Guid Id(string name)
        {
            var value=Text(name); if (!Guid.TryParseExact(value,"D",out var id) || id==Guid.Empty || value!=id.ToString("D")) throw new ArgumentException(); return id;
        }
        var options=DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        await using var connection=new NpgsqlConnection(options.ConnectionString); await connection.OpenAsync();
        if (!await InstallationIssuerBinding.RegisterAsync(connection,Id("tenant"),Id("installation"),Id("generation"),Text("issuer"),Text("clientId"),Text("audience"),
            Text("adminOrigin"),Text("realm"),Id("clientUuid"),Guid.ParseExact(correlationId,"N"),CancellationToken.None)) throw new ArgumentException();
        ProcessDiagnostic.Write(Console.Out,"crm-migrate","issuer_binding_updated",correlationId,status:"updated"); return 0;
    }
    catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_COMMIT_UNKNOWN")
    { ProcessDiagnostic.Write(Console.Error,"crm-migrate","issuer_binding_failed",correlationId,reasonToken:"INSTALL_COMMIT_UNKNOWN"); return 1; }
    catch
    { ProcessDiagnostic.Write(Console.Error,"crm-migrate","issuer_binding_failed",correlationId,reasonToken:"INSTALL_ISSUER_BINDING_UNAVAILABLE"); return 1; }
    finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
}
if (args.Length == 2 && args[0] == "--receiver-trust")
{
    byte[]? file=null, snapshot=null;
    try
    {
        if (!Path.IsPathFullyQualified(args[1]) || new FileInfo(args[1]).Length is <1 or >1048576) throw new ArgumentException();
        file=await File.ReadAllBytesAsync(args[1]);
        if (file.Length is <1 or >1048576) throw new ArgumentException();
        using var document=JsonDocument.Parse(file,new JsonDocumentOptions { MaxDepth=20,AllowDuplicateProperties=false });
        var root=document.RootElement;
        string[] names=["expectedRevision","trust"];
        if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=names.Length ||
            root.EnumerateObject().Any(p => !names.Contains(p.Name,StringComparer.Ordinal))) throw new ArgumentException();
        var expected=root.GetProperty("expectedRevision").GetInt64();
        snapshot=Encoding.UTF8.GetBytes(root.GetProperty("trust").GetRawText());
        var connectionOptions=DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        await using var connection=new NpgsqlConnection(connectionOptions.ConnectionString);
        await connection.OpenAsync();
        var revision=await IntegrationReceiverTrustStore.ReplaceAsync(connection,snapshot,expected,Guid.ParseExact(correlationId,"N"),CancellationToken.None);
        if (revision is null) throw new InvalidOperationException();
        ProcessDiagnostic.Write(Console.Out,"crm-migrate","receiver_trust_updated",correlationId,status:"updated");
        return 0;
    }
    catch (InvalidOperationException error) when (error.Message==ReceiverTrustCutover.Required)
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","receiver_trust_witness_failed",correlationId,reasonToken:ReceiverTrustCutover.Required);
        return 1;
    }
    catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_COMMIT_UNKNOWN")
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","receiver_trust_failed",correlationId,reasonToken:"INSTALL_COMMIT_UNKNOWN");
        return 1;
    }
    catch
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","receiver_trust_failed",correlationId,reasonToken:"INTEGRATION_RECEIVER_TRUST_UNAVAILABLE");
        return 1;
    }
    finally { if (file is not null) CryptographicOperations.ZeroMemory(file); if (snapshot is not null) CryptographicOperations.ZeroMemory(snapshot); }
}
if (args.Length == 2 && args[0] is "--integration-gate-role" or "--installation-disable-role" or "--installation-issuer-role")
{
    var operation=args[0] switch { "--installation-disable-role" => "installation_disable", "--installation-issuer-role" => "installation_issuer", _ => "integration_gate" };
    try
    {
        var gateRole=args[1]; var targetAppRole=Environment.GetEnvironmentVariable("Database__ApplicationRole");
        if (gateRole.Length is <1 or >63 || gateRole.Contains('\0') || string.IsNullOrWhiteSpace(targetAppRole)) throw new ArgumentException();
        var connectionOptions=DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        await using var connection=new NpgsqlConnection(connectionOptions.ConnectionString);
        await connection.OpenAsync();
        if (args[0]=="--installation-disable-role")
            await DatabaseRoleGrants.ApplyInstallationDisableRuntimeAsync(connection,gateRole,targetAppRole,CancellationToken.None);
        else if (args[0]=="--installation-issuer-role")
            await DatabaseRoleGrants.ApplyInstallationIssuerRuntimeAsync(connection,gateRole,targetAppRole,CancellationToken.None);
        else await DatabaseRoleGrants.ApplyIntegrationGateRuntimeAsync(connection,gateRole,targetAppRole,CancellationToken.None);
        ProcessDiagnostic.Write(Console.Out,"crm-migrate",operation+"_provisioned",correlationId,status:"updated");
        return 0;
    }
    catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_COMMIT_UNKNOWN")
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate",operation+"_failed",correlationId,reasonToken:"INSTALL_COMMIT_UNKNOWN");
        return 1;
    }
    catch (InvalidOperationException error) when (error.Message=="INSTALL_WORKER_ROLE_UNSAFE")
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate",operation+"_failed",correlationId,reasonToken:args[0] switch { "--installation-disable-role" => "INSTALL_DISABLE_ROLE_UNSAFE", "--installation-issuer-role" => "INSTALL_ISSUER_ROLE_UNSAFE", _ => "INTEGRATION_GATE_ROLE_UNSAFE" });
        return 1;
    }
    catch
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate",operation+"_failed",correlationId,reasonToken:args[0] switch { "--installation-disable-role" => "INSTALL_DISABLE_UNAVAILABLE", "--installation-issuer-role" => "INSTALL_ISSUER_UNAVAILABLE", _ => "INTEGRATION_GATE_UNAVAILABLE" });
        return 1;
    }
}
if (args.Length == 2 && args[0] == "--installation-worker-role")
{
    try
    {
        var workerRole=args[1]; var targetAppRole=Environment.GetEnvironmentVariable("Database__ApplicationRole");
        if (workerRole.Length is <1 or >63 || workerRole.Contains('\0') || string.IsNullOrWhiteSpace(targetAppRole)) throw new ArgumentException();
        var connectionOptions=DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        await using var connection=new NpgsqlConnection(connectionOptions.ConnectionString);
        await connection.OpenAsync();
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(connection,workerRole,targetAppRole,CancellationToken.None);
        ProcessDiagnostic.Write(Console.Out,"crm-migrate","installation_worker_provisioned",correlationId,status:"updated");
        return 0;
    }
    catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_COMMIT_UNKNOWN")
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","installation_worker_failed",correlationId,reasonToken:"INSTALL_COMMIT_UNKNOWN");
        return 1;
    }
    catch (InvalidOperationException error) when (error.Message=="INSTALL_WORKER_ROLE_UNSAFE")
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","installation_worker_failed",correlationId,reasonToken:"INSTALL_WORKER_ROLE_UNSAFE");
        return 1;
    }
    catch
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","installation_worker_failed",correlationId,reasonToken:"INSTALL_WORKER_UNAVAILABLE");
        return 1;
    }
}
if (args.Length == 2 && args[0] == "--installation-policy")
{
    try
    {
        if (!Path.IsPathFullyQualified(args[1]) || new FileInfo(args[1]).Length is <1 or >1048576) throw new ArgumentException();
        using var document=JsonDocument.Parse(await File.ReadAllBytesAsync(args[1]),new JsonDocumentOptions { MaxDepth=20,AllowDuplicateProperties=false });
        var root=document.RootElement;
        string[] names=["trust","allowedOrigins","privateNetworks","expectedTrustRevision","expectedEgressRevision"];
        if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=names.Length ||
            root.EnumerateObject().Any(property => !names.Contains(property.Name,StringComparer.Ordinal))) throw new ArgumentException();
        static string[] Strings(JsonElement value) => value.EnumerateArray().Select(item => item.GetString() ?? throw new ArgumentException()).ToArray();
        var trust=Encoding.UTF8.GetBytes(root.GetProperty("trust").GetRawText());
        var origins=Strings(root.GetProperty("allowedOrigins")); var networks=Strings(root.GetProperty("privateNetworks"));
        var expectedTrust=root.GetProperty("expectedTrustRevision").GetInt64(); var expectedEgress=root.GetProperty("expectedEgressRevision").GetInt64();
        var connectionOptions=DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
        await using var connection=new NpgsqlConnection(connectionOptions.ConnectionString);
        await connection.OpenAsync();
        await using var transaction=await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await InstallationOperatorBootstrap.ApplyAsync(connection,transaction,trust,origins,networks,expectedTrust,expectedEgress,Guid.ParseExact(correlationId,"N"),CancellationToken.None);
        try { await transaction.CommitAsync(); }
        catch { ProcessDiagnostic.Write(Console.Error,"crm-migrate","installation_policy_failed",correlationId,reasonToken:"INSTALL_COMMIT_UNKNOWN"); return 1; }
        ProcessDiagnostic.Write(Console.Out,"crm-migrate","installation_policy_updated",correlationId,status:"updated");
        return 0;
    }
    catch (InvalidOperationException error) when (error.Message==ReceiverTrustCutover.Required)
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","receiver_trust_witness_failed",correlationId,reasonToken:ReceiverTrustCutover.Required);
        return 1;
    }
    catch
    {
        ProcessDiagnostic.Write(Console.Error,"crm-migrate","installation_policy_failed",correlationId,reasonToken:"INSTALL_OPERATOR_UNAVAILABLE");
        return 1;
    }
}
if (args.Length > 0)
{
    var local = args.Length == 1 && args[0] == "--local-bootstrap";
    try
    {
        if (!local) throw new ArgumentException();
        string Setting(string name) => Environment.GetEnvironmentVariable("LocalBootstrap__" + name) ?? throw new ArgumentException();
        var options = new LocalBootstrapOptions(Setting("AdminConnectionString"), Setting("DatabaseName"),
            Setting("ProjectId"), Setting("MigratorSecretFile"), Setting("ApplicationSecretFile"));
        await LocalDatabaseBootstrap.RunAsync(options, CancellationToken.None);
        ProcessDiagnostic.Write(Console.Out, "crm-bootstrap", "bootstrap_completed", correlationId, status: "bootstrapped");
        return 0;
    }
    catch (Exception error)
    {
        ProcessDiagnostic.Write(Console.Error, local ? "crm-bootstrap" : "crm-migrate", "bootstrap_failed", correlationId,
            reasonToken: error is LocalSecretStateMismatchException ? "LOCAL_SECRET_STATE_MISMATCH" :
                error is ArgumentException ? "LOCAL_CONFIGURATION_INVALID" : "LOCAL_BOOTSTRAP_FAILED");
        return 1;
    }
}
DatabaseOptions configuration;
var applicationRole = Environment.GetEnvironmentVariable("Database__ApplicationRole");
try
{
    configuration = DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__Platform"));
    if (string.IsNullOrWhiteSpace(applicationRole)) throw new ArgumentException();
}
catch
{
    ProcessDiagnostic.Write(Console.Error, "crm-migrate", "configuration_failed", correlationId,
        reasonToken: "DATABASE_CONFIGURATION_INVALID");
    return 1;
}

try
{
    await using var connection = new NpgsqlConnection(configuration.ConnectionString);
    await connection.OpenAsync();
    await DatabaseRoleGrants.ValidateAsync(connection, applicationRole, CancellationToken.None);
    var options = new DbContextOptionsBuilder<PlatformDbContext>()
        .UseNpgsql(connection, provider => provider.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema))
        .Options;
    await using var context = new PlatformDbContext(options);
    await context.Database.MigrateAsync();
    await DatabaseRoleGrants.ApplyAsync(connection, applicationRole, CancellationToken.None);
    ProcessDiagnostic.Write(Console.Out, "crm-migrate", "migration_completed", correlationId, status: "migrated");
    return 0;
}
catch
{
    ProcessDiagnostic.Write(Console.Error, "crm-migrate", "migration_failed", correlationId,
        reasonToken: "DATABASE_MIGRATION_FAILED");
    return 1;
}
