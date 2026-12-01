namespace Platform.Infrastructure.Integrations;

// Construct once from operator-controlled configuration, never from a request or tenant data.
public sealed class DirectProbeProfiles
{
    private readonly IReadOnlyDictionary<string,Uri> targets;

    public DirectProbeProfiles(string? setting)
    {
        var entries=new Dictionary<string,Uri>(StringComparer.Ordinal);
        if (setting is not null)
        {
            foreach (var entry in setting.Split(';'))
            {
                var parts=entry.Split(' ');
                if (parts.Length!=2 || !Uri.TryCreate(parts[0],UriKind.Absolute,out var origin) ||
                    origin.Scheme!=Uri.UriSchemeHttps || origin.UserInfo.Length!=0 || origin.Query.Length!=0 || origin.Fragment.Length!=0 ||
                    origin.AbsolutePath!="/" || EndpointPolicy.CanonicalOrigin(origin)!=parts[0] ||
                    !ValidPath(parts[1]) || !entries.TryAdd(parts[0],new Uri(origin,parts[1])))
                    throw new ArgumentException("DIRECT_PROBE_PROFILE_INVALID");
            }
        }
        targets=entries;
    }

    public Uri? Resolve(string savedBaseUrl)
    {
        if (!Uri.TryCreate(savedBaseUrl,UriKind.Absolute,out var saved) || saved.Scheme!=Uri.UriSchemeHttps ||
            saved.UserInfo.Length!=0 || saved.Query.Length!=0 || saved.Fragment.Length!=0) return null;
        return targets.GetValueOrDefault(EndpointPolicy.CanonicalOrigin(saved));
    }

    private static bool ValidPath(string path) => path.Length is >0 and <=512 && path[0]=='/' &&
        !path.Contains("//",StringComparison.Ordinal) && path.All(c=>char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~') &&
        path.Split('/').All(segment=>segment is not ("." or ".."));
}
