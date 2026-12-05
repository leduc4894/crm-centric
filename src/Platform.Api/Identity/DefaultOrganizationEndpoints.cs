using Npgsql;
using Platform.Api.Operations;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Identity;

namespace Platform.Api.Identity;

public static class DefaultOrganizationEndpoints
{
    public static IEndpointRouteBuilder MapDefaultOrganizationEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/organization/default", GetAsync)
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        return endpoints;
    }

    private static async Task GetAsync(HttpContext context, IConfiguration configuration)
    {
        var ct = context.RequestAborted;
        Guid tenantId;
        try
        {
            tenantId = DefaultOrganizationOptions.Parse(configuration);
        }
        catch (ArgumentException)
        {
            await OperationalErrors.WriteProblemAsync(context, 503, "DEFAULT_ORGANIZATION_CONFIGURATION_INVALID", ct);
            return;
        }

        try
        {
            await using var connection = new NpgsqlConnection(DatabaseOptions.Parse(configuration.GetConnectionString("Platform")).ConnectionString);
            await connection.OpenAsync(ct);
            var auth = await TenantAuthorization.BeginForTenantAsync(context, connection, tenantId, false, ct, TenantPermission.ActiveMembership);
            await using var transaction = auth.Transaction;
            if (transaction is null)
            {
                await OperationalErrors.WriteProblemAsync(context, 403, "TENANT_ACCESS_DENIED", ct);
                return;
            }

            var rows = await MembershipLookup.ListAsync(connection, context.User.FindFirst("iss")!.Value,
                context.User.FindFirst("sub")!.Value, TenantCursor.Predecessor(tenantId), 1, ct);
            if (rows.Count != 1 || rows[0].Id != tenantId || rows[0].Status != "active")
            {
                await OperationalErrors.WriteProblemAsync(context, 403, "TENANT_ACCESS_DENIED", ct);
                return;
            }
            await transaction.CommitAsync(ct);
            await context.Response.WriteAsJsonAsync(rows[0], cancellationToken: ct);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            await OperationalErrors.WriteProblemAsync(context, 503, "IDENTITY_STORE_UNAVAILABLE", ct);
        }
    }
}
