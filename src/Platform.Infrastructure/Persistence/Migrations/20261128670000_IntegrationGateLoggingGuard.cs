using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128670000_IntegrationGateLoggingGuard")]
public sealed class IntegrationGateLoggingGuard : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.gate_sensitive_logging_safe() RETURNS boolean
        LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT platform.bootstrap_sensitive_logging_safe()
        $f$;
        REVOKE ALL ON FUNCTION platform.gate_sensitive_logging_safe() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.gate_sensitive_logging_safe();");
}
