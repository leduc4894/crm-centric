using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201053000_DirectCredentialGrantAuthority")]
public sealed class DirectCredentialGrantAuthority : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql(DirectCredentialLedgerHardening.HardenAcl);
    // A rollback must not reinstate untrusted grants. The configured application role
    // is regranted only by the validated migrator after migrations complete.
    protected override void Down(MigrationBuilder migrations) { }
}
