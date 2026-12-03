using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;

namespace Platform.Api.Integrations;

internal static class DirectEventReviewEndpoints
{
    private const string CursorKind = "event-reviews-time-desc";
    private const string Unavailable = "EVENT_REVIEW_UNAVAILABLE";

    internal static void MapDirectEventReviewEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/integrations/event-reviews", ListAsync)
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
    }

    private sealed record Candidate(Guid ContactId, long Version);
    private sealed record Review(Guid InboxId, Guid ConnectionId, string Source, string Type, string OccurredAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Candidate? Candidate)
    {
        public string State => "review";
    }

    private static string PublicLabel(HMACSHA256 signer, string field, string value)
    {
        var input = Encoding.UTF8.GetBytes(field + "\0" + value);
        try
        {
            var digest = signer.ComputeHash(input);
            return field + "-" + Convert.ToHexStringLower(digest.AsSpan(0, 16));
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    private static Task Error(HttpContext ctx, int status, string reason) =>
        OperationalErrors.WriteProblemAsync(ctx, status, reason, ctx.RequestAborted);

    private static async Task ListAsync(HttpContext ctx, IConfiguration config)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!TenantAuthorization.HasScope(ctx.User, "integrations.install"))
        {
            await Error(ctx, 403, "INSUFFICIENT_SCOPE");
            return;
        }
        await TenantEndpointTransaction.RunAsync(ctx, config, false, async (db, tx, tenant, commit) =>
        {
            var query = ctx.Request.Query;
            var limit = 20;
            if (query.Any(q => q.Key is not ("limit" or "cursor") || q.Value.Count != 1) ||
                (query.TryGetValue("limit", out var sizes) && (!int.TryParse(sizes[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100)))
            {
                await Error(ctx, 400, "REQUEST_INVALID");
                return;
            }
            if (!CrmCollectionCursor.TryCreate(config, out var cursor))
            {
                await Error(ctx, 503, Unavailable);
                return;
            }
            // Catalog labels accept free text. Scope their public aliases to this tenant and purpose.
            if (!CursorSigningKey.TryCreate(config, key => new HMACSHA256(HMACSHA256.HashData(key,
                    Encoding.UTF8.GetBytes($"crm.direct-event-review.labels.v1/{tenant:D}"))), out var labelSigner))
            {
                await Error(ctx, 503, Unavailable);
                return;
            }
            using var labels = labelSigner!;
            Guid? anchor = null;
            if (query.TryGetValue("cursor", out var token))
            {
                if (!cursor!.TryDecode(token[0]!, tenant, CursorKind, null, out var id))
                {
                    await Error(ctx, 400, "CURSOR_INVALID");
                    return;
                }
                anchor = id;
            }
            var ct = ctx.RequestAborted;
            await using var command = new NpgsqlCommand("SELECT * FROM platform.list_direct_event_reviews($1,$2,$3,$4,$5)", db, tx);
            command.Parameters.AddWithValue(tenant);
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)anchor ?? DBNull.Value });
            command.Parameters.AddWithValue(limit + 1);
            command.Parameters.AddWithValue(ctx.User.FindFirst("iss")!.Value);
            command.Parameters.AddWithValue(ctx.User.FindFirst("sub")!.Value);
            var items = new List<Review>();
            await using (var rows = await command.ExecuteReaderAsync(ct))
            {
                while (await rows.ReadAsync(ct))
                    items.Add(new(rows.GetGuid(0), rows.GetGuid(1), PublicLabel(labels, "source", rows.GetString(2)),
                        PublicLabel(labels, "type", rows.GetString(3)),
                        rows.GetString(4), rows.IsDBNull(5) ? null : new(rows.GetGuid(5), rows.GetInt64(6))));
            }
            string? nextCursor = null;
            if (items.Count > limit)
            {
                items.RemoveAt(limit);
                nextCursor = cursor!.Encode(tenant, CursorKind, null, items[^1].InboxId);
            }
            await commit();
            await ctx.Response.WriteAsJsonAsync(new { items, nextCursor }, ct);
        }, TenantPermission.IntegrationsInstall, Unavailable);
    }
}
