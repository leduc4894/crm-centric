using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201040000_OperatorProvisionAuthority")]
public sealed class OperatorProvisionAuthority : Migration
{
    // Reinstall the corrected routine for databases that already recorded migration 390.
    protected override void Up(MigrationBuilder migrations) =>
        migrations.Sql(OperatorProvisionIntent.VerifyEnrollmentAcl + "\n" + OperatorProvisionIntent.Routine);

    // Keep the ACL fence and exact login lookup when reverting to 390.
    protected override void Down(MigrationBuilder migrations) => migrations.Sql(OperatorProvisionIntent.VerifyEnrollmentAcl);
}
