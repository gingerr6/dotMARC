using DotMarc.Data;
using DotMarc.IpEnrichment;
using DotMarc.Reporting;

namespace DotMarc.Senders;

/// <summary>One sender of one domain's mail over the Sources tab's window, as the automatic review sees it: a
/// recognised service (all of its IPs together) or a single IP, with how much of its mail passed each check aligned
/// with the domain (the DMARC verdict, not the raw signature).</summary>
public sealed record SenderCandidate(
    SenderIdentity Identity,
    int Volume,
    int DkimAlignedPassVolume,
    int SpfAlignedPassVolume,
    int DmarcPassVolume,
    IReadOnlyList<SourceAggregate> Sources,
    IReadOnlyDictionary<string, string?> HostNames,
    IReadOnlyDictionary<string, (string? Organization, string? Country)> Owners)
{
    public double DkimAlignedShare => Volume == 0 ? 0 : (double)DkimAlignedPassVolume / Volume;
    public double DmarcPassShare => Volume == 0 ? 0 : (double)DmarcPassVolume / Volume;
}

/// <summary>Builds a domain's senders the same way the Sources tab does (same window, same forwarding and spoof
/// checks, same identity), so the review looks at exactly the senders a person would see as Unreviewed.</summary>
public static class SenderCandidateBuilder
{
    public static List<SenderCandidate> Build(Domain domain, IReadOnlyList<Report> reportsInWindow,
        IReadOnlyDictionary<string, IpHostName> hostNames, IReadOnlyDictionary<string, IpInfo> owners, IReadOnlyList<IpRange> ranges,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? envelopeMxHosts = null)
    {
        var recordsByIp = reportsInWindow.SelectMany(report => report.Records).ToLookup(record => record.SourceIp);
        var perSource = new List<(SenderIdentity Identity, SourceAggregate Source, string? HostName, string? Organization, string? Country)>();
        foreach (var source in DomainStatistics.GetSourceAggregates(reportsInWindow))
        {
            hostNames.TryGetValue(source.SourceIp, out var cachedName);
            var (organization, country) = owners.TryGetValue(source.SourceIp, out var info)
                ? (info.Organization, info.Country)
                : IpRangeMatcher.FindContaining(ranges, source.SourceIp) is { } range ? (range.Organization, range.Country) : (null, null);
            var evidence = recordsByIp[source.SourceIp].ToList();
            var forwarding = ForwardingDetector.Detect(source.Volume, evidence.Select(ForwardingEvidence.From), cachedName?.HostName, envelopeMxHosts);
            var misconfigured = MisconfiguredSenderDetector.Detect(source.Volume, cachedName?.HostName, evidence.Select(MisconfiguredEvidence.From));
            var listed = domain.BlocklistStatus == BlocklistStatus.Listed && SpoofHeuristic.DetailMentionsIp(domain.BlocklistDetail, source.SourceIp);
            var spoof = SpoofHeuristic.Assess(new SpoofEvidence(source.SourceIp, source.Volume,
                source.SpfResult == AuthResult.Pass || source.DkimResult == AuthResult.Pass, cachedName?.HostName, cachedName is not null, listed, domain.Name));
            var identity = SenderIdentity.For(source.SourceIp, cachedName?.HostName, organization, forwarding, spoof, misconfigured);
            perSource.Add((identity, source, cachedName?.HostName, organization, country));
        }

        return perSource
            .GroupBy(entry => entry.Identity.Key)
            .Select(group =>
            {
                var records = group.SelectMany(entry => recordsByIp[entry.Source.SourceIp]).ToList();
                return new SenderCandidate(
                    group.First().Identity,
                    records.Sum(record => record.MessageCount),
                    records.Where(record => record.DkimResult == AuthResult.Pass).Sum(record => record.MessageCount),
                    records.Where(record => record.SpfResult == AuthResult.Pass).Sum(record => record.MessageCount),
                    records.Where(DomainStatistics.IsPassing).Sum(record => record.MessageCount),
                    group.Select(entry => entry.Source).ToList(),
                    group.ToDictionary(entry => entry.Source.SourceIp, entry => entry.HostName),
                    group.ToDictionary(entry => entry.Source.SourceIp, entry => (entry.Organization, entry.Country)));
            })
            .OrderByDescending(candidate => candidate.Volume)
            .ToList();
    }
}

/// <summary>The automatic review's decision about one sender: what to record and why. A null outcome means the rules
/// can't decide; the AI step may, and otherwise it's left for a person.</summary>
public sealed record SenderReviewDecision(SenderReviewOutcome? Outcome, string Reason);

/// <summary>The rules step of the automatic review. It decides only what is safe without judgement: a recognised
/// service whose mail carries a DKIM signature aligned with the domain was set up by whoever runs the domain (nobody
/// else holds its keys), so it is the domain's own sender. Everything else is left for the AI step or a person. In
/// particular SPF alone is not enough on a shared platform: any other Microsoft 365 or Google customer passes the
/// same include.</summary>
public static class SenderReviewRules
{
    /// <summary>The share of a service's mail that must pass DKIM aligned with the domain. A little below all of it, so
    /// a few forwarded or mangled messages don't stop a real service being recognised.</summary>
    public const double DkimShareNeeded = 0.9;

    public static SenderReviewDecision Decide(SenderCandidate candidate, string domainName)
    {
        var identity = candidate.Identity;
        if (identity.IsMisconfiguredOwnSender)
        {
            return new(null, identity.MisconfiguredReason
                ?? "Looks like the domain's own sender that isn't set up for DMARC, so it's left for a person.");
        }

        var dkimShare = Percent(candidate.DkimAlignedShare);
        if (identity.IsService && candidate.Volume > 0 && candidate.DkimAlignedShare >= DkimShareNeeded)
        {
            return new(SenderReviewOutcome.Approved,
                $"Recognised as {identity.Label}, and {dkimShare} of its {candidate.Volume:N0} messages passed DKIM signed as {domainName}. " +
                "Only someone who runs the domain can set that up.");
        }

        if (identity.IsService && candidate.SpfAlignedPassVolume > 0)
        {
            return new(null,
                $"Recognised as {identity.Label}, but it passes on SPF only: just {dkimShare} of its mail passed DKIM signed as {domainName}. " +
                $"Other {identity.Label} customers can pass the same SPF, so a person should confirm it's this domain's.");
        }

        if (identity.IsService)
        {
            return new(null, $"Recognised as {identity.Label}, but its mail isn't passing DMARC for {domainName}, so it may not be the domain's.");
        }

        return new(null, candidate.DmarcPassVolume > 0
            ? $"Not a recognised service. {Percent(candidate.DmarcPassShare)} of its mail passed DMARC for {domainName}, so it may be the domain's own server."
            : $"Not a recognised service, and none of its mail passed DMARC for {domainName}.");
    }

    private static string Percent(double share) => share.ToString("P0", System.Globalization.CultureInfo.InvariantCulture).Replace(" ", "");
}
