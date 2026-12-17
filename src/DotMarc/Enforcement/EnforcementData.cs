using DotMarc.Data;
using DotMarc.IpEnrichment;
using DotMarc.Senders;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Enforcement;

/// <summary>Loads what EnforcementReadiness needs for a set of domains in a few queries: each sender's mail over the last
/// EnforcementReadiness.DaysNeeded days (recognised services grouped, from cached host names and owners), the domains'
/// sender decisions, and when each first reported.</summary>
public static class EnforcementData
{
    public static async Task<Dictionary<int, EnforcementAssessment>> AssessAsync(DotMarcDbContext db, IReadOnlyList<Domain> domains, DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var domainIds = domains.Select(domain => domain.Id).ToList();
        var windowStart = nowUtc.AddDays(-EnforcementReadiness.DaysNeeded);

        var perIp = await db.ReportRecords.AsNoTracking()
            .Where(record => domainIds.Contains(record.Report.DomainId) && record.Report.ReceivedUtc >= windowStart)
            .GroupBy(record => new { record.Report.DomainId, record.SourceIp })
            .Select(group => new
            {
                group.Key.DomainId,
                group.Key.SourceIp,
                Volume = group.Sum(record => record.MessageCount),
                Passing = group.Where(record => record.SpfResult == AuthResult.Pass || record.DkimResult == AuthResult.Pass).Sum(record => record.MessageCount),
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Only mail that didn't pass SPF can be forwarded mail, so only its records are loaded to look for signs of it.
        // Spf, Dkim and Overrides are three collections. Without a split query EF joins them into one result, and
        // Development throws on that, which took the domain page down the first time it was opened.
        var rawEvidence = await db.ReportRecords.AsNoTracking()
            .Where(record => domainIds.Contains(record.Report.DomainId) && record.Report.ReceivedUtc >= windowStart && record.SpfResult != AuthResult.Pass)
            .AsSplitQuery()
            .Select(record => new
            {
                record.Report.DomainId,
                record.SourceIp,
                record.MessageCount,
                record.HeaderFrom,
                record.SpfResult,
                record.DkimResult,
                Spf = record.AuthDetails.Where(detail => detail.Mechanism == DmarcAuthMechanism.Spf).Select(detail => new { detail.Domain, detail.Result, detail.Scope }).ToList(),
                Dkim = record.AuthDetails.Where(detail => detail.Mechanism == DmarcAuthMechanism.Dkim).Select(detail => new { detail.Domain, detail.Result }).ToList(),
                Overrides = record.OverrideReasons.Select(reason => reason.Type).ToList(),
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var forwardingEvidence = rawEvidence.ToLookup(record => (record.DomainId, record.SourceIp), record => new ForwardingEvidence(
            record.MessageCount, record.HeaderFrom, record.SpfResult, record.Spf.Select(detail => detail.Domain).ToList(),
            record.Dkim.Select(detail => (detail.Domain, detail.Result)).ToList(), record.Overrides));
        var misconfiguredEvidence = rawEvidence.ToLookup(record => (record.DomainId, record.SourceIp), record => new MisconfiguredEvidence(
            record.MessageCount, record.HeaderFrom, record.SpfResult, record.DkimResult,
            record.Spf.Select(detail => new SpfAuthResult(detail.Domain, detail.Result, detail.Scope)).ToList(),
            record.Dkim.Select(detail => (detail.Domain, detail.Result)).ToList()));

        var firstReports = await db.Reports.AsNoTracking()
            .Where(report => domainIds.Contains(report.DomainId))
            .GroupBy(report => report.DomainId)
            .Select(group => new { DomainId = group.Key, First = group.Min(report => report.ReceivedUtc) })
            .ToDictionaryAsync(row => row.DomainId, row => row.First, cancellationToken).ConfigureAwait(false);

        var approvals = (await db.SenderApprovals.AsNoTracking().Where(approval => domainIds.Contains(approval.DomainId)).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(approval => approval.DomainId);

        var ips = perIp.Select(row => row.SourceIp).Distinct().ToList();
        var hostNames = await IpHostNameService.GetCachedAsync(db, ips, cancellationToken).ConfigureAwait(false);
        var owners = await IpInfoService.GetCachedAsync(db, ips, cancellationToken).ConfigureAwait(false);
        var ranges = await IpInfoService.GetCachedRangesAsync(db, cancellationToken).ConfigureAwait(false);

        var domainsById = domains.ToDictionary(domain => domain.Id);
        var sendersByDomain = perIp
            .GroupBy(row => row.DomainId)
            .ToDictionary(group => group.Key, group => group
                .Select(row =>
                {
                    var cachedName = hostNames.GetValueOrDefault(row.SourceIp);
                    // The filter's own DKIM needs the cached reverse-DNS name. Matching the envelope domain's MX hosts
                    // is not done here: this runs for every domain at once, and those lookups happen on the Sources
                    // tab, in the automatic review and in the unapproved-sender check, where they can be capped.
                    var forwarding = ForwardingDetector.Detect(row.Volume, forwardingEvidence[(row.DomainId, row.SourceIp)], cachedName?.HostName);
                    var misconfigured = MisconfiguredSenderDetector.Detect(row.Volume, cachedName?.HostName, misconfiguredEvidence[(row.DomainId, row.SourceIp)]);
                    var domain = domainsById[row.DomainId];
                    var spoof = SpoofHeuristic.Assess(new SpoofEvidence(row.SourceIp, row.Volume, row.Passing > 0, cachedName?.HostName,
                        cachedName is not null, domain.BlocklistStatus == BlocklistStatus.Listed && SpoofHeuristic.DetailMentionsIp(domain.BlocklistDetail, row.SourceIp), domain.Name));
                    return (Row: row, Identity: SenderIdentity.For(row.SourceIp, cachedName?.HostName,
                        owners.GetValueOrDefault(row.SourceIp)?.Organization ?? IpRangeMatcher.FindContaining(ranges, row.SourceIp)?.Organization,
                        forwarding, spoof, misconfigured));
                })
                .GroupBy(item => item.Identity.Key)
                .Select(sender => new SenderVolume(sender.First().Identity, sender.Sum(item => item.Row.Volume), sender.Sum(item => item.Row.Passing)))
                .ToList());

        return domains.ToDictionary(domain => domain.Id, domain => EnforcementReadiness.Assess(
            domain,
            sendersByDomain.GetValueOrDefault(domain.Id) ?? [],
            approvals[domain.Id].ToDictionary(approval => approval.SenderKey, approval => approval.Status),
            firstReports.TryGetValue(domain.Id, out var first) ? first : null,
            nowUtc));
    }
}
