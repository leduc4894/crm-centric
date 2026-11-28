using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Platform.Infrastructure.Integration;

/// <summary>Validates and canonicalizes the v1 manifest URL identity; does not authorize or fetch a URL.</summary>
public static class ManifestUrlIdentity
{
    public static bool TryCanonicalize(string? input, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrEmpty(input) || input.Length > 2048 ||
            input.Any(c => c <= 0x20 || c >= 0x7f || c is '\\' or '?' or '#')) return false;
        const string scheme = "https://";
        if (!input.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = input[scheme.Length..];
        var slash = rest.IndexOf('/');
        var authority = slash < 0 ? rest : rest[..slash];
        var path = slash < 0 ? "/" : rest[slash..];
        if (authority.Length == 0 || authority.Contains('@') || !ValidPath(path)) return false;

        string host;
        string? port = null;
        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close <= 1) return false;
            var literal = authority[1..close];
            if (literal.Contains('%') || !IPAddress.TryParse(literal, out var ip) ||
                ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.IsIPv4MappedToIPv6) return false;
            host = "[" + ip.ToString().ToLowerInvariant() + "]";
            var suffix = authority[(close + 1)..];
            if (suffix.Length > 0)
            {
                if (suffix[0] != ':') return false;
                port = suffix[1..];
            }
        }
        else
        {
            var colon = authority.IndexOf(':');
            var rawHost = colon < 0 ? authority : authority[..colon];
            if (colon >= 0) port = authority[(colon + 1)..];
            if (!TryHost(rawHost, out host)) return false;
        }
        if (port is not null)
        {
            if (port.Length == 0 || port.Any(c => c is < '0' or > '9') ||
                !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535) return false;
            port = number == 443 ? null : number.ToString(CultureInfo.InvariantCulture);
        }
        canonical = scheme + host + (port is null ? "" : ":" + port) + path;
        if (canonical.Length <= 2048) return true;
        canonical = "";
        return false;
    }

    private static bool TryHost(string value, out string host)
    {
        host = "";
        if (value.Length is < 1 or > 253 || value.EndsWith('.') || value.Contains(':')) return false;
        if (IPAddress.TryParse(value, out var ip))
        {
            var parts = value.Split('.');
            if (ip.AddressFamily != AddressFamily.InterNetwork || parts.Length != 4 ||
                parts.Any(p => p.Length == 0 || p.Length > 3 || (p.Length > 1 && p[0] == '0') ||
                               p.Any(c => c is < '0' or > '9') || !int.TryParse(p, out var n) || n > 255)) return false;
            host = value;
            return true;
        }
        var labels = value.Split('.');
        if (labels.All(label => label.Length > 0 &&
            (label.All(c => c is >= '0' and <= '9') ||
             label.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && label.Length > 2 && label[2..].All(Uri.IsHexDigit)))) return false;
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(c => !(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))) return false;
            if (label.StartsWith("xn--", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var idn = new IdnMapping { UseStd3AsciiRules = true };
                    if (!string.Equals(idn.GetAscii(idn.GetUnicode(label)), label, StringComparison.OrdinalIgnoreCase)) return false;
                }
                catch (ArgumentException) { return false; }
            }
        }
        host = value.ToLowerInvariant();
        return true;
    }

    private static bool ValidPath(string path)
    {
        foreach (var segment in path.Split('/'))
        {
            var dots = new StringBuilder();
            for (var i = 0; i < segment.Length; i++)
            {
                var c = segment[i];
                if (c == '%')
                {
                    if (i + 2 >= segment.Length || !Uri.IsHexDigit(segment[i + 1]) || !Uri.IsHexDigit(segment[i + 2])) return false;
                    if (segment[i + 1] == '2' && segment[i + 2] is 'e' or 'E') dots.Append('.');
                    else dots.Append('%');
                    i += 2;
                }
                else
                {
                    if (!(char.IsAsciiLetterOrDigit(c) || "-._~!$&'()*+,;=:@".Contains(c))) return false;
                    dots.Append(c);
                }
            }
            if (dots.ToString() is "." or "..") return false;
        }
        return true;
    }
}
