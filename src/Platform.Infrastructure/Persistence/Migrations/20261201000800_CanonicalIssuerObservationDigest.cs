using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000800_CanonicalIssuerObservationDigest")]
public sealed class CanonicalIssuerObservationDigest : Migration
{
    // JSON serialization of nested timestamptz and bytea values inherits the
    // function's settings. Enrollment and every later read must use one encoding.
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        ALTER FUNCTION platform.primary_issuer_observation_snapshot(uuid,uuid,uuid,bigint,uuid,bytea)
          SET TimeZone TO 'UTC' SET bytea_output TO 'hex';
        """);

    protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        ALTER FUNCTION platform.primary_issuer_observation_snapshot(uuid,uuid,uuid,bigint,uuid,bytea)
          RESET TimeZone RESET bytea_output;
        """);
}
