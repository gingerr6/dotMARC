namespace DotMarc.Dns;

/// <summary>Optional blocklist lookup settings, bound from the <c>Blocklists</c> configuration section
/// (environment variable <c>Blocklists__DqsKey</c>, or <c>Blocklists:DqsKey</c> in appsettings).</summary>
public sealed class BlocklistOptions
{
    public const string SectionName = "Blocklists";

    /// <summary>Spamhaus Data Query Service key. When it is a single DNS label, ZEN is queried as
    /// <c>&lt;reversed-ip&gt;.&lt;key&gt;.zen.dq.spamhaus.net</c>, which Spamhaus answers even when this
    /// server's resolver is a public one. Empty keeps the public mirror <c>zen.spamhaus.org</c>.</summary>
    public string? DqsKey { get; set; }

    /// <summary>The key as one DNS label, or null when it is unset or not safe to put in a query name.</summary>
    public static string? NormalizeDqsKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var trimmed = key.Trim().ToLowerInvariant();
        if (trimmed.Length is < 1 or > 63 || trimmed[0] == '-' || trimmed[^1] == '-')
        {
            return null;
        }

        foreach (var character in trimmed)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return null;
            }
        }

        return trimmed;
    }
}
