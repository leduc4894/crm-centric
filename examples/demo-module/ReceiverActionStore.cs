using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

internal enum ReceiverEffectOutcome { Success,NotFound,Conflict,Unavailable }
internal sealed record ReceiverEffectResult(ReceiverEffectOutcome Outcome,string? Message)
{
    public override string ToString() => nameof(ReceiverEffectResult);
}

// This is the independent module's database, never the CRM database. Only a
// single-use, request-bound fresh gate decision can reach the local effect.
internal sealed class ReceiverActionStore : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly Guid installation;
    private ReceiverActionStore(NpgsqlDataSource source,Guid installation) { this.source=source; this.installation=installation; }

    internal static ReceiverActionStore? Load(IConfiguration configuration,IHostEnvironment environment,Guid installation)
    {
        var path=configuration["DemoModule:Storage:ConnectionFile"];
        if (string.IsNullOrEmpty(path)) return null;
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) || new FileInfo(path).Length is <1 or >16384) throw new ArgumentException();
        var mode=File.GetUnixFileMode(path);
        if ((mode & (UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0) throw new ArgumentException();
        var bytes=new byte[16385];
        try
        {
            using var file=File.OpenRead(path); var count=0; int read;
            while (count<bytes.Length && (read=file.Read(bytes,count,bytes.Length-count))!=0) count+=read;
            if (count is <1 or >16384) throw new ArgumentException();
            var connection=new NpgsqlConnectionStringBuilder(new UTF8Encoding(false,true).GetString(bytes,0,count)) {
                IncludeErrorDetail=false,LogParameters=false,Enlist=false,Multiplexing=false,NoResetOnClose=false,
                ApplicationName="demo-module",Timeout=5,CommandTimeout=5,MaxPoolSize=16,MinPoolSize=0
            };
            var testLoopback=environment.IsEnvironment("Testing") && IPAddress.TryParse(connection.Host,out var ip) && IPAddress.IsLoopback(ip) && connection.SslMode==SslMode.Disable;
            if ((!testLoopback && connection.SslMode!=SslMode.VerifyFull) || string.IsNullOrWhiteSpace(connection.Host) || connection.Host.Contains(',') ||
                string.IsNullOrWhiteSpace(connection.Database) || string.IsNullOrWhiteSpace(connection.Username)) throw new ArgumentException();
            return new(new NpgsqlDataSourceBuilder(connection.ConnectionString).Build(),installation);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<ReceiverEffectResult> ApplyAsync(Guid run,string hash,string externalId,string message,string token,
        ReceiverGateEvidence evidence,ReceiverTokenProfile profile,CancellationToken ct)
    {
        try
        {
            await using var connection=await source.OpenConnectionAsync(ct);
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await using (var safety=new NpgsqlCommand("""
                SELECT current_setting('fsync')='on' AND current_setting('full_page_writes')='on'
                  AND current_setting('log_parameter_max_length')::integer=0 AND current_setting('log_parameter_max_length_on_error')::integer=0
                  AND to_regnamespace('platform') IS NULL AND to_regnamespace('audit') IS NULL
                  AND NOT has_schema_privilege(current_user,'demo','CREATE')
                  AND NOT has_table_privilege(current_user,'demo.installation','SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                  AND NOT has_table_privilege(current_user,'demo.members','SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                  AND NOT has_table_privilege(current_user,'demo.echo_effects','SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                  AND NOT EXISTS (SELECT FROM pg_catalog.pg_roles r WHERE (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
                    AND pg_catalog.pg_has_role(current_user,r.oid,'MEMBER'))
                  AND EXISTS (SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_roles owner ON owner.oid=p.proowner
                    WHERE p.oid=to_regprocedure('demo.apply_echo(uuid,uuid,text,text,text)') AND p.prosecdef
                      AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT owner.rolsuper AND NOT owner.rolbypassrls AND NOT owner.rolreplication
                      AND NOT pg_catalog.pg_has_role(current_user,p.proowner,'MEMBER')
                      AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND has_function_privilege(current_user,p.oid,'EXECUTE')
                      AND NOT has_function_privilege(current_user,p.oid,'EXECUTE WITH GRANT OPTION'))
                """,connection,transaction))
                if (await safety.ExecuteScalarAsync(ct) is not true) return new(ReceiverEffectOutcome.Unavailable,null);
            if (!evidence.TryTake(run,hash)) return new(ReceiverEffectOutcome.Unavailable,null);
            string? outcome,result;
            await using (var command=new NpgsqlCommand("SELECT outcome,result_message FROM demo.apply_echo(@installation,@run,@hash,@external,@message)",connection,transaction))
            {
                command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("run",run); command.Parameters.AddWithValue("hash",hash);
                command.Parameters.AddWithValue("external",externalId); command.Parameters.AddWithValue("message",message);
                await using var reader=await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return new(ReceiverEffectOutcome.Unavailable,null);
                outcome=reader.IsDBNull(0) ? null : reader.GetString(0); result=reader.IsDBNull(1) ? null : reader.GetString(1);
            }
            if (!evidence.IsFreshForCommit || !await profile.ValidateAsync(token) || !evidence.IsFreshForCommit)
                return new(ReceiverEffectOutcome.Unavailable,null);
            if (outcome=="not_found") return new(ReceiverEffectOutcome.NotFound,null);
            if (outcome=="conflict") return new(ReceiverEffectOutcome.Conflict,null);
            if (outcome is not ("created" or "replayed") || result is null) return new(ReceiverEffectOutcome.Unavailable,null);
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException) { return new(ReceiverEffectOutcome.Unavailable,null); }
            if (!evidence.IsFreshForCommit || !await profile.ValidateAsync(token) || !evidence.IsFreshForCommit) return new(ReceiverEffectOutcome.Unavailable,null);
            return new(ReceiverEffectOutcome.Success,result);
        }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        { return new(ReceiverEffectOutcome.Unavailable,null); }
    }
    public ValueTask DisposeAsync() => source.DisposeAsync();
}
