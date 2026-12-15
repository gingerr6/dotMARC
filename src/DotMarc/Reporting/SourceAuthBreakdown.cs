using DotMarc.Data;

namespace DotMarc.Reporting;

/// <summary>Groups one source IP's report records by the checks the receiver actually ran, so a source that failed
/// the same way in every report is one row instead of one per report. The aligned SPF and DKIM results stay part of
/// the group: those are what DMARC used, and they can disagree with a check that passed for some other domain.</summary>
public static class SourceAuthBreakdown
{
    public static SourceAuthInput From(Report report, ReportRecord record) => new(
        record.SourceIp,
        report.ReportingOrg,
        report.DateRangeBeginUtc,
        report.DateRangeEndUtc,
        record.MessageCount,
        record.Disposition,
        record.SpfResult,
        record.DkimResult,
        record.HeaderFrom,
        (record.AuthDetails ?? []).Select(detail => new SourceAuthCheckInput(detail.Mechanism, detail.Domain, detail.Result, detail.Selector, detail.Scope)).ToList());

    /// <summary>Every source IP in these reports, each with its groups. An IP with records but no auth_results is still
    /// present: the group says the receiver reported no check.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<SourceAuthGroup>> BySource(IEnumerable<Report> reports) =>
        reports
            .SelectMany(report => report.Records.Select(record => From(report, record)))
            .GroupBy(input => input.SourceIp, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Group(group), StringComparer.Ordinal);

    /// <summary>Busiest combination first. Records are the same combination when the header-From, disposition, aligned
    /// results and the set of checks match, ignoring letter case, check order and a trailing dot.</summary>
    public static IReadOnlyList<SourceAuthGroup> Group(IEnumerable<SourceAuthInput> records)
    {
        var ordered = records
            .OrderBy(record => record.DateRangeBeginUtc)
            .ThenBy(record => record.ReportingOrg, StringComparer.OrdinalIgnoreCase)
            .ThenBy(record => record.MessageCount)
            .ToList();

        return ordered
            .GroupBy(Key, StringComparer.Ordinal)
            .Select(ToGroup)
            .OrderByDescending(group => group.MessageCount)
            .ThenByDescending(group => group.DateRangeEndUtc)
            .ThenBy(group => group.HeaderFrom, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Disposition)
            .ThenBy(group => group.SpfResult)
            .ThenBy(group => group.DkimResult)
            .ToList();
    }

    /// <summary>The warning on a row. A Helo name is the server's own name; DMARC uses the envelope domain (MFrom)
    /// when the report has one, so a Helo name that isn't the From domain isn't the reason the source failed.</summary>
    public static bool ShouldHighlight(SourceAuthGroup group, SourceAuthCheck check)
    {
        if (check.Aligned)
        {
            return false;
        }

        if (check.Mechanism == DmarcAuthMechanism.Spf
            && string.Equals(check.Scope, "helo", StringComparison.OrdinalIgnoreCase)
            && group.Checks.Any(other => other.Mechanism == DmarcAuthMechanism.Spf && IsEnvelope(other.Scope) && !string.IsNullOrWhiteSpace(other.Domain)))
        {
            return false;
        }

        return true;
    }

    private static bool IsEnvelope(string? scope) =>
        string.IsNullOrWhiteSpace(scope) || string.Equals(scope, "mfrom", StringComparison.OrdinalIgnoreCase);

    private static SourceAuthGroup ToGroup(IGrouping<string, SourceAuthInput> grouping)
    {
        var records = grouping.ToList();
        var headerFrom = records[0].HeaderFrom.Trim().TrimEnd('.');
        var orgs = new List<string>();
        foreach (var record in records)
        {
            var org = record.ReportingOrg.Trim();
            if (org.Length > 0 && orgs.All(existing => !string.Equals(existing, org, StringComparison.OrdinalIgnoreCase)))
            {
                orgs.Add(org);
            }
        }

        orgs.Sort(StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var checks = new List<SourceAuthCheck>();
        foreach (var record in records)
        {
            foreach (var check in record.Checks ?? [])
            {
                if (!seen.Add(CheckKey(check)))
                {
                    continue;
                }

                var domain = check.Domain.Trim().TrimEnd('.');
                checks.Add(new SourceAuthCheck(
                    check.Mechanism,
                    domain,
                    check.Result,
                    BlankToNull(check.Selector),
                    BlankToNull(check.Scope),
                    DomainStatistics.AlignsWithHeaderFrom(domain, headerFrom)));
            }
        }

        checks.Sort(CompareChecks);
        return new SourceAuthGroup(
            records.Min(record => record.DateRangeBeginUtc),
            records.Max(record => record.DateRangeEndUtc),
            orgs,
            records.Sum(record => record.MessageCount),
            records[0].Disposition,
            records[0].SpfResult,
            records[0].DkimResult,
            headerFrom,
            checks);
    }

    private static string Key(SourceAuthInput record)
    {
        var details = (record.Checks ?? []).Select(CheckKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return string.Join('\u001e', Norm(record.HeaderFrom), (int)record.Disposition, (int)record.SpfResult, (int)record.DkimResult, string.Join('\u001f', details));
    }

    private static string CheckKey(SourceAuthCheckInput check) =>
        string.Join('|', (int)check.Mechanism, Norm(check.Domain), (int)check.Result, Norm(check.Selector), Norm(check.Scope));

    private static string Norm(string? value) => value?.Trim().TrimEnd('.').ToLowerInvariant() ?? "";

    private static string? BlankToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>Envelope SPF, then Helo, then DKIM signatures by domain and selector.</summary>
    private static int CompareChecks(SourceAuthCheck left, SourceAuthCheck right)
    {
        var order = Rank(left).CompareTo(Rank(right));
        if (order != 0)
        {
            return order;
        }

        order = StringComparer.OrdinalIgnoreCase.Compare(left.Domain, right.Domain);
        if (order != 0)
        {
            return order;
        }

        order = StringComparer.OrdinalIgnoreCase.Compare(left.Selector, right.Selector);
        if (order != 0)
        {
            return order;
        }

        order = StringComparer.OrdinalIgnoreCase.Compare(left.Scope, right.Scope);
        return order != 0 ? order : left.Result.CompareTo(right.Result);
    }

    private static int Rank(SourceAuthCheck check) => check.Mechanism == DmarcAuthMechanism.Dkim
        ? 2
        : string.Equals(check.Scope, "helo", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}

public sealed record SourceAuthInput(
    string SourceIp,
    string ReportingOrg,
    DateTimeOffset DateRangeBeginUtc,
    DateTimeOffset DateRangeEndUtc,
    int MessageCount,
    DispositionResult Disposition,
    AuthResult SpfResult,
    AuthResult DkimResult,
    string HeaderFrom,
    IReadOnlyList<SourceAuthCheckInput> Checks);

public sealed record SourceAuthCheckInput(
    DmarcAuthMechanism Mechanism,
    string Domain,
    DmarcMechanismResult Result,
    string? Selector,
    string? Scope);

/// <summary>One way this IP authenticated, across every report that said the same thing. The dates span those reports
/// and the reporters are listed once each.</summary>
public sealed record SourceAuthGroup(
    DateTimeOffset DateRangeBeginUtc,
    DateTimeOffset DateRangeEndUtc,
    IReadOnlyList<string> ReportingOrgs,
    int MessageCount,
    DispositionResult Disposition,
    AuthResult SpfResult,
    AuthResult DkimResult,
    string HeaderFrom,
    IReadOnlyList<SourceAuthCheck> Checks);

/// <summary><see cref="Aligned"/> is false when <see cref="Domain"/> isn't the header-From domain. That is the usual
/// reason the aligned result above it is Fail even though this check passed.</summary>
public sealed record SourceAuthCheck(
    DmarcAuthMechanism Mechanism,
    string Domain,
    DmarcMechanismResult Result,
    string? Selector,
    string? Scope,
    bool Aligned);
