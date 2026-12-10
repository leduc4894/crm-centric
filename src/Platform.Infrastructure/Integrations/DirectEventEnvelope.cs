using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integrations;

internal sealed record DirectEventEnvelope(string Source, string Type)
{
    // Announced positive UTC leap seconds through 2016-12-31. This table must
    // be updated when IERS announces another leap second; there is no network
    // lookup during event admission. Source: NIST Time Scale Data Archive.
    private static readonly HashSet<int> PositiveLeapDays =
    [
        19720630, 19721231, 19731231, 19741231, 19751231, 19761231, 19771231,
        19781231, 19791231, 19810630, 19820630, 19830630, 19850630, 19871231,
        19891231, 19901231, 19920630, 19930630, 19940630, 19951231, 19970630,
        19981231, 20051231, 20081231, 20120630, 20150630, 20161231
    ];
    // Full validation is for new events only. Duplicate admission must use its
    // stored hash and version rather than revalidating against a current schema.
    internal static bool TryParse(byte[] body, string headerId, out DirectEventEnvelope? result)
    {
        result = null;
        if (body.Length is 0 or > 262144) return false;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 64
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 6 ||
                !Text(root, "specversion", out var version) || version != "1.0" ||
                !Text(root, "id", out var id) || id != headerId || id.Length is < 1 or > 128 ||
                id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or ':' or '-')) ||
                !Text(root, "source", out var source) || source.Length == 0 ||
                !Text(root, "type", out var type) || type.Length == 0 ||
                !Text(root, "time", out var time) ||
                !ValidTimestamp(time) ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return false;
            result = new(source, type);
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (RegexMatchTimeoutException) { return false; }
    }

    // RFC 3339 permits lower-case t/z, arbitrary fractional precision and
    // offsets through 23:59. DateTimeOffset's +/-14 hour limit is narrower.
    private static bool ValidTimestamp(string value)
    {
        var match = Regex.Match(value,
            @"\A(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})[Tt](?<hour>[0-9]{2}):(?<minute>[0-9]{2}):(?<second>[0-9]{2})(?:\.[0-9]+)?(?:[Zz]|(?<offsetSign>[+-])(?<offsetHour>[0-9]{2}):(?<offsetMinute>[0-9]{2}))\z",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        if (!match.Success || !DateOnly.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return false;
        static int Number(Group group) => int.Parse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var hour = Number(match.Groups["hour"]); var minute = Number(match.Groups["minute"]); var second = Number(match.Groups["second"]);
        var offsetHour = match.Groups["offsetHour"].Success ? Number(match.Groups["offsetHour"]) : 0;
        var offsetMinute = match.Groups["offsetMinute"].Success ? Number(match.Groups["offsetMinute"]) : 0;
        if (hour >= 24 || minute >= 60 || second > 60 || offsetHour >= 24 || offsetMinute >= 60) return false;
        if (second < 60) return true;
        var offset = (offsetHour * 60 + offsetMinute) * (match.Groups["offsetSign"].Value == "-" ? -1 : 1);
        try
        {
            var utc = date.ToDateTime(new TimeOnly(hour, minute, 59)).AddMinutes(-offset);
            return utc.Hour == 23 && utc.Minute == 59 && PositiveLeapDays.Contains(utc.Year * 10000 + utc.Month * 100 + utc.Day);
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    private static bool Text(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()!;
        return true;
    }
}
