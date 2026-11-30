using System.Globalization;
using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Observability;

internal static class ReceiverTrustWitnessCommand
{
    internal static async Task<int> RunAsync(string[] args,Guid correlation,CancellationToken ct)
    {
        byte[]? snapshot=null;
        int Failed(string reason)
        {
            ProcessDiagnostic.Write(Console.Error,"crm-migrate","receiver_trust_witness_failed",correlation.ToString("N"),reasonToken:reason);
            return 1;
        }
        try
        {
            bool publish=args.Length==6 && args[1]=="publish";
            if ((!publish && !(args.Length==3 && args[1]=="verify")) ||
                !Guid.TryParseExact(args[2],"D",out var stream) || stream==Guid.Empty)
                return Failed("RECEIVER_TRUST_WITNESS_INPUT_INVALID");
            long expected=0;
            if (publish)
            {
                if (!Guid.TryParseExact(args[3],"D",out var operation) || operation==Guid.Empty)
                    return Failed("RECEIVER_TRUST_WITNESS_INPUT_INVALID");
                correlation=operation;
                if (!long.TryParse(args[4],NumberStyles.None,CultureInfo.InvariantCulture,out expected) || expected==long.MaxValue ||
                    !Path.IsPathFullyQualified(args[5])) return Failed("RECEIVER_TRUST_WITNESS_INPUT_INVALID");
                await using var input=File.OpenRead(args[5]);
                if (!input.CanSeek || input.Length is <1 or >262144) return Failed("RECEIVER_TRUST_WITNESS_INPUT_INVALID");
                snapshot=new byte[checked((int)input.Length)];
                await input.ReadExactlyAsync(snapshot,ct);
                if (input.ReadByte()!=-1) return Failed("RECEIVER_TRUST_WITNESS_INPUT_INVALID");
            }
            await using var crm=Connect("ConnectionStrings__Platform");
            await using var witness=Connect("ConnectionStrings__ReceiverTrustWitness");
            await crm.OpenAsync(ct);
            await witness.OpenAsync(ct);
            var crmCluster=await VerifiedClusterAsync(crm,ct);
            var witnessCluster=await VerifiedClusterAsync(witness,ct);
            if (crmCluster is null || witnessCluster is null || crmCluster==witnessCluster)
                return Failed("RECEIVER_TRUST_WITNESS_PROFILE_INVALID");
            var result=publish
                ? await ReceiverTrustWitness.PublishAsync(crm,witness,stream,expected,correlation,snapshot!,ct)
                : await ReceiverTrustWitness.MatchesAsync(crm,witness,stream,ct,correlation);
            if (!result.Success) return Failed(result.Reason);
            ProcessDiagnostic.Write(Console.Out,"crm-migrate",publish ? "receiver_trust_witness_published" : "receiver_trust_witness_verified",
                correlation.ToString("N"),status:publish ? "published" : "verified");
            return 0;
        }
        catch (BootstrapProcessingException failure) { return Failed(failure.Reason); }
        catch (ArgumentException) { return Failed("RECEIVER_TRUST_WITNESS_PROFILE_INVALID"); }
        catch { return Failed("RECEIVER_TRUST_WITNESS_UNKNOWN"); }
        finally { if (snapshot is not null) CryptographicOperations.ZeroMemory(snapshot); }
    }

    private static NpgsqlConnection Connect(string variable)
    {
        var profile=new NpgsqlConnectionStringBuilder(DatabaseOptions.Parse(Environment.GetEnvironmentVariable(variable)).ConnectionString)
        { Pooling=false,Enlist=false,Multiplexing=false,LogParameters=false,IncludeErrorDetail=false };
        if (profile.SslMode!=SslMode.VerifyFull || profile.Host!.Contains(',') || Path.IsPathRooted(profile.Host))
            throw new ArgumentException();
        return new NpgsqlConnection(profile.ConnectionString);
    }

    private static async Task<long?> VerifiedClusterAsync(NpgsqlConnection connection,CancellationToken ct)
    {
        const string sql="""
            SELECT system_identifier FROM pg_catalog.pg_control_system(),pg_catalog.pg_stat_ssl
            WHERE pid=pg_catalog.pg_backend_pid() AND ssl
            """;
        await using var command=new NpgsqlCommand(sql,connection);
        return await command.ExecuteScalarAsync(ct) as long?;
    }
}
