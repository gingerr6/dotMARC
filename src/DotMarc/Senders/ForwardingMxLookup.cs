using DotMarc.MtaSts;

namespace DotMarc.Senders;

/// <summary>MX hosts for the envelope domains <see cref="ForwardingDetector.EnvelopeDomainsToCheck"/> names. Uses
/// <see cref="IMxHostsLookup"/>, the same DNS-over-HTTPS lookup the MTA-STS page uses, and remembers each answer so
/// the Sources tab and the daily review don't ask again for a domain they already resolved. Only a few uncached
/// domains are looked up per call; a lookup that fails is remembered as no hosts for a short while rather than
/// retried on every page view.</summary>
public static class ForwardingMxLookup
{
    internal const int DefaultMaxLookups = 8;

    /// <summary>How long a domain that has MX hosts is remembered. Mail hosts change rarely.</summary>
    internal static readonly TimeSpan RememberedFor = TimeSpan.FromHours(12);

    /// <summary>How long a domain that had no MX hosts, or whose lookup failed, is remembered before another try.</summary>
    internal static readonly TimeSpan NothingFoundFor = TimeSpan.FromHours(1);

    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (IReadOnlyList<string> Hosts, DateTimeOffset Until)> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearCache() => Cache.Clear();

    /// <summary>Hosts keyed by envelope domain. LookupsMade counts queries that went to DNS; a remembered domain does
    /// not. maxLookups caps those queries. Domains past the cap are left out until a later call.</summary>
    public static async Task<(IReadOnlyDictionary<string, IReadOnlyList<string>> Hosts, int LookupsMade)> LookupAsync(
        IMxHostsLookup lookup, IEnumerable<string> domains, CancellationToken cancellationToken, int maxLookups = DefaultMaxLookups)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var lookupsMade = 0;
        foreach (var domain in domains.Select(ForwardingDetector.NormalizeHost).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Cache.TryGetValue(domain, out var cached) && cached.Until > DateTimeOffset.UtcNow)
            {
                result[domain] = cached.Hosts;
                continue;
            }

            if (lookupsMade >= maxLookups)
            {
                continue;
            }

            lookupsMade++;
            var hosts = await QueryAsync(lookup, domain, cancellationToken).ConfigureAwait(false);
            Cache[domain] = (hosts, DateTimeOffset.UtcNow + (hosts.Count > 0 ? RememberedFor : NothingFoundFor));
            result[domain] = hosts;
        }

        return (result, lookupsMade);
    }

    private static async Task<IReadOnlyList<string>> QueryAsync(IMxHostsLookup lookup, string domain, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LookupTimeout);
        try
        {
            var hosts = await lookup.LookupAsync(domain, timeout.Token).ConfigureAwait(false);
            return hosts
                .Select(ForwardingDetector.NormalizeHost)
                .Where(host => host.Length > 0 && host != ".")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A failed lookup is "no MX hosts", so the source isn't called a forwarder on this evidence. The empty
            // answer is remembered briefly by the caller.
            return [];
        }
    }
}
