using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086100_DirectProjectionRotationAuthority")]
public sealed class DirectProjectionRotationAuthority : Migration
{
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        ALTER FUNCTION integration.invalidate_rotated_projection() SECURITY DEFINER;
        """);

    // Retain the restricted trigger authority while the 860 trigger exists.
    // Downgrading past 860 removes the function after fencing active work.
    protected override void Down(MigrationBuilder migration) { }
}
