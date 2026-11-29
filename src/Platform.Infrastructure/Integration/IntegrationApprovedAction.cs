using System.Text.Json;

namespace Platform.Infrastructure.Integration;

// This is descriptor evidence, not an authorization decision. Call only with
// the currently approved snapshot, under the same lock as the replay reservation.
internal static class IntegrationApprovedAction
{
    internal static bool Matches(ValidatedManifest manifest, string actionId, string endpoint,
        IReadOnlyCollection<string> tokenScopes, IReadOnlyCollection<string> bindingScopes)
    {
        if (manifest is null || string.IsNullOrEmpty(actionId) || string.IsNullOrEmpty(endpoint) || tokenScopes is null || bindingScopes is null)
            return false;
        if (!manifest.Document.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            return false;
        var matches = actions.EnumerateArray().Where(action => action.GetProperty("id").GetString() == actionId).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].GetProperty("endpoint").GetString() != endpoint)
            return false;
        return matches[0].GetProperty("requiredScopes").EnumerateArray().All(scope =>
            scope.GetString() is { Length: > 0 } value && tokenScopes.Contains(value, StringComparer.Ordinal) &&
            bindingScopes.Contains(value, StringComparer.Ordinal));
    }
}
