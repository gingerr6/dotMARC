using DotMarc.Data;
using DotMarc.Reporting;

namespace DotMarc.Senders;

/// <summary>One report record, cut down to what <see cref="ForwardingDetector"/> reads: the domains SPF was checked for
/// (the envelope sender) and the DKIM signatures' domains and results.</summary>
public sealed record ForwardingEvidence(int MessageCount, string HeaderFrom, AuthResult SpfResult, IReadOnlyList<string> SpfDomains,
    IReadOnlyList<(string Domain, DmarcMechanismResult Result)> DkimSignatures, IReadOnlyList<DmarcPolicyOverrideType> OverrideTypes)
{
    public static ForwardingEvidence From(ReportRecord record) => new(record.MessageCount, record.HeaderFrom, record.SpfResult,
        record.AuthDetails.Where(detail => detail.Mechanism == DmarcAuthMechanism.Spf).Select(detail => detail.Domain).ToList(),
        record.AuthDetails.Where(detail => detail.Mechanism == DmarcAuthMechanism.Dkim).Select(detail => (detail.Domain, detail.Result)).ToList(),
        record.OverrideReasons.Select(reason => reason.Type).ToList());
}

/// <summary>Tells mail the domain really sent, but that reached the receiver through someone else's server, from mail an
/// impostor sent. Forwarding (a mailbox rule, an alias, a mailing list, or a recipient's filtering service such as
/// Avanan, Perception Point or SiteGround's inbound filter) keeps the domain's DKIM signature on the message but sends
/// it from a server that isn't in the domain's SPF. Either the signature breaks because the message was changed on the
/// way (a rewritten link, a banner), which a sender never does to its own mail, or it survives and the envelope sender
/// is still the domain's, which a service sending for the domain directly would have in its SPF. An impostor can't sign
/// as the domain, so their mail has no signature of the domain's at all. Receivers also sometimes say outright that
/// mail was forwarded. A forwarder that re-addresses the message to the recipient's own envelope (SRS) and leaves the
/// signature intact looks, on those two facts alone, like a service the domain uses. It is counted only with something
/// else: the filter signed the message again from the same organisation as the sending server's name, or that server
/// is the envelope domain's own mail host.</summary>
public static class ForwardingDetector
{
    private static readonly DmarcPolicyOverrideType[] ForwardedOverrides =
        [DmarcPolicyOverrideType.Forwarded, DmarcPolicyOverrideType.TrustedForwarder, DmarcPolicyOverrideType.MailingList];

    /// <summary>Two-label public suffixes, so the registrable domain of a .co.uk name is the name above the suffix
    /// rather than the suffix itself. Not a full public-suffix list: only enough that two unrelated names under the
    /// same country suffix aren't treated as one organisation.</summary>
    private static readonly HashSet<string> MultiPartSuffixes = new(StringComparer.Ordinal)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk", "me.uk", "net.uk", "ltd.uk", "plc.uk",
        "com.au", "net.au", "org.au", "edu.au",
        "co.nz", "net.nz", "org.nz",
        "co.za", "com.br", "com.mx", "co.jp", "co.in", "com.sg", "com.tr",
    };

    /// <summary>Why a source's mail looks forwarded, or null when it doesn't: most of its messages must carry the
    /// domain's own signature without passing SPF, or have been reported as forwarded. totalVolume is all the source's
    /// messages; records need only include the ones that didn't pass SPF. sourceHostName is the source IP's
    /// reverse-DNS name, when it is known. envelopeMxHosts maps an envelope (SPF) domain to the hosts in its MX
    /// records; only candidates from <see cref="EnvelopeDomainsToCheck"/> need to be present.</summary>
    public static string? Detect(int totalVolume, IEnumerable<ForwardingEvidence> records, string? sourceHostName = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? envelopeMxHosts = null)
    {
        if (totalVolume <= 0)
        {
            return null;
        }

        var host = NormalizeHost(sourceHostName);
        var mxHosts = MxByDomain(envelopeMxHosts);
        int reported = 0, intact = 0, broken = 0, relayed = 0;
        foreach (var record in records.Where(record => record.SpfResult != AuthResult.Pass))
        {
            if (record.OverrideTypes.Any(ForwardedOverrides.Contains))
            {
                reported += record.MessageCount;
                continue;
            }

            var own = record.DkimSignatures.Where(signature => signature.Result != DmarcMechanismResult.None && Aligned(signature.Domain, record.HeaderFrom)).ToList();
            if (own.Any(signature => signature.Result == DmarcMechanismResult.Pass))
            {
                if (record.SpfDomains.Any(domain => Aligned(domain, record.HeaderFrom)))
                {
                    intact += record.MessageCount;
                }
                else if (host.Length > 0 && (HasRelaySignature(record, host) || EnvelopeMxMatches(record, host, mxHosts)))
                {
                    relayed += record.MessageCount;
                }
            }
            else if (own.Count > 0)
            {
                broken += record.MessageCount;
            }
        }

        if ((reported + intact + broken + relayed) * 2 < totalVolume)
        {
            return null;
        }

        // A tie goes to what a receiver said, then a broken signature, then mail a filter passed on, then an intact
        // signature. Broken has to outnumber intact before it wins, which is how it already behaved.
        if (reported >= intact && reported >= broken && reported >= relayed)
        {
            return "Receivers reported this mail as forwarded.";
        }

        if (broken > intact && broken >= relayed)
        {
            return "Its mail carries the domain's own DKIM signature, broken on the way, from a server not in the domain's SPF: the domain's real mail, forwarded or passed through a filtering service that changed it. An impostor couldn't have signed it.";
        }

        if (relayed > intact)
        {
            return "Its mail carries the domain's own DKIM signature, re-sent by the recipient's mail filter under the recipient's own envelope address: the domain's real mail, passed on. An impostor couldn't have signed it.";
        }

        return "Its mail carries the domain's own DKIM signature and envelope sender, from a server not in the domain's SPF: the domain's real mail, forwarded on. An impostor couldn't have signed it.";
    }

    /// <summary>Envelope domains worth an MX lookup: the domain's own DKIM passed, SPF did not pass for an aligned
    /// domain, and the sending server's name doesn't already match a second signature. An empty list means no lookup
    /// is needed. Callers should look these up only, and only a few of them.</summary>
    public static IReadOnlyList<string> EnvelopeDomainsToCheck(IEnumerable<ForwardingEvidence> records, string? sourceHostName)
    {
        var host = NormalizeHost(sourceHostName);
        if (host.Length == 0)
        {
            return [];
        }

        var domains = new List<string>();
        foreach (var record in records)
        {
            if (record.SpfResult == AuthResult.Pass || record.OverrideTypes.Any(ForwardedOverrides.Contains) || HasRelaySignature(record, host))
            {
                continue;
            }

            if (!record.DkimSignatures.Any(signature => signature.Result == DmarcMechanismResult.Pass && Aligned(signature.Domain, record.HeaderFrom)))
            {
                continue;
            }

            if (record.SpfDomains.Any(domain => Aligned(domain, record.HeaderFrom)))
            {
                continue;
            }

            foreach (var domain in record.SpfDomains)
            {
                var name = NormalizeHost(domain);
                if (name.Length > 0 && !Aligned(domain, record.HeaderFrom))
                {
                    domains.Add(name);
                }
            }
        }

        return domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A passing DKIM signature from somewhere other than the From domain, whose name belongs to the same
    /// organisation as the server that sent the message. The filter received the mail and signed it again.</summary>
    private static bool HasRelaySignature(ForwardingEvidence record, string sourceHost) =>
        record.DkimSignatures.Any(signature => signature.Result == DmarcMechanismResult.Pass
            && !Aligned(signature.Domain, record.HeaderFrom)
            && SharesRegistrableOrSuffix(signature.Domain, sourceHost));

    /// <summary>The envelope domain's MX hosts belong to the same organisation as the sending server, so that server
    /// is the envelope domain's own mail filter passing the message on.</summary>
    private static bool EnvelopeMxMatches(ForwardingEvidence record, string sourceHost, Dictionary<string, IReadOnlyList<string>>? mxHosts)
    {
        if (mxHosts is null)
        {
            return false;
        }

        foreach (var domain in record.SpfDomains)
        {
            if (Aligned(domain, record.HeaderFrom) || !mxHosts.TryGetValue(NormalizeHost(domain), out var hosts))
            {
                continue;
            }

            if (hosts.Any(mx => SharesRegistrableDomain(mx, sourceHost)))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, IReadOnlyList<string>>? MxByDomain(IReadOnlyDictionary<string, IReadOnlyList<string>>? envelopeMxHosts)
    {
        if (envelopeMxHosts is null)
        {
            return null;
        }

        var mxHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (domain, hosts) in envelopeMxHosts)
        {
            var name = NormalizeHost(domain);
            if (name.Length > 0)
            {
                mxHosts[name] = hosts;
            }
        }

        return mxHosts;
    }

    internal static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return "";
        }

        return host.Trim().TrimEnd('.').ToLowerInvariant();
    }

    /// <summary>The same name, one under the other, or the same registrable domain (the name above the public suffix).</summary>
    internal static bool SharesRegistrableOrSuffix(string left, string right)
    {
        var a = NormalizeHost(left);
        var b = NormalizeHost(right);
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        return a == b
            || a.EndsWith("." + b, StringComparison.Ordinal)
            || b.EndsWith("." + a, StringComparison.Ordinal)
            || SharesRegistrableDomain(a, b);
    }

    /// <summary>Both names sit under the same registrable domain, such as mx10 and delivery under mailspamprotection.com.</summary>
    internal static bool SharesRegistrableDomain(string left, string right)
    {
        var a = Registrable(left);
        var b = Registrable(right);
        return a is not null && a == b;
    }

    private static string? Registrable(string host)
    {
        var labels = NormalizeHost(host).Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2)
        {
            return null;
        }

        var suffix = labels[^2] + "." + labels[^1];
        var count = MultiPartSuffixes.Contains(suffix) ? 3 : 2;
        return labels.Length < count ? null : string.Join('.', labels[^count..]);
    }

    /// <summary>Relaxed alignment by the same-or-subdomain rule DomainStatistics uses (no public suffix list).</summary>
    private static bool Aligned(string signingDomain, string headerFrom) =>
        DomainStatistics.AlignsWithHeaderFrom(signingDomain, headerFrom);
}
