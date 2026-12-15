using System.Net;
using System.Net.Http.Json;
using DotMarc.Api;
using DotMarc.Data;
using DotMarc.IpEnrichment;
using DotMarc.Reporting;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DotMarc.Tests.Api;

[Collection("Postgres")]
public sealed class SourceEndpointTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private ApiTestHost _host = null!;

    public SourceEndpointTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => _host = await ApiTestHost.StartAsync(_fixture);

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static Report ReportWith(DateTimeOffset receivedUtc, params (string SourceIp, int Count, AuthResult Spf, AuthResult Dkim, DispositionResult Disposition)[] records)
    {
        var report = new Report
        {
            ReportingOrg = "google.com", ReportId = Guid.NewGuid().ToString(), DateRangeBeginUtc = receivedUtc.AddDays(-1), DateRangeEndUtc = receivedUtc,
            RawXml = "<feedback/>", ReceivedUtc = receivedUtc, AuthDetailBackfilledUtc = receivedUtc,
        };
        foreach (var (sourceIp, count, spf, dkim, disposition) in records)
        {
            report.Records.Add(new ReportRecord { SourceIp = sourceIp, MessageCount = count, Disposition = disposition, SpfResult = spf, DkimResult = dkim, HeaderFrom = "example" });
        }

        return report;
    }

    private async Task<int> SeedMixedAsync(string name)
    {
        var received = DateTimeOffset.UtcNow.AddDays(-2);
        return await _host.SeedDomainAsync(name, configure: domain => domain.Reports.Add(ReportWith(received,
            ("192.0.2.30", 50, AuthResult.Pass, AuthResult.Pass, DispositionResult.None),
            ("192.0.2.31", 10, AuthResult.Fail, AuthResult.Fail, DispositionResult.Quarantine),
            ("192.0.2.31", 4, AuthResult.Pass, AuthResult.Fail, DispositionResult.None),
            ("192.0.2.32", 6, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject))));
    }

    [Fact]
    public async Task Sources_MatchDomainStatistics_BusiestFirst()
    {
        var domainId = await SeedMixedAsync("api-sources.example");
        var (_, secret) = await _host.CreateKeyAsync([Permission.DomainsView]);
        using var client = _host.ClientFor(secret);

        var page = await client.GetFromJsonAsync<ApiPage<ApiSourceDetail>>("/api/v1/domains/api-sources.example/sources");

        await using var context = _host.CreateContext();
        var reports = await context.Reports.Where(report => report.DomainId == domainId).Include(report => report.Records).ToListAsync();
        var expected = DomainStatistics.GetSourceAggregates(reports).OrderByDescending(source => source.Volume).ThenBy(source => source.SourceIp)
            .Select(source => (source.SourceIp, source.Volume, source.SpfResult.ToString(), source.DkimResult.ToString(), source.Disposition.ToString()));
        Assert.Equal(expected, page!.Items.Select(source => (source.Ip, source.Volume, source.Spf, source.Dkim, source.Disposition)));
        var mixed = page.Items.Single(source => source.Ip == "192.0.2.31");
        Assert.Equal((14, 4, 10), (mixed.Volume, mixed.Passed, mixed.Failed));
        Assert.Equal(4d / 14, mixed.PassRate!.Value, precision: 6);
    }

    [Fact]
    public async Task Filters_NarrowSources()
    {
        await SeedMixedAsync("api-sources-filter.example");
        var (_, secret) = await _host.CreateKeyAsync([Permission.DomainsView]);
        using var client = _host.ClientFor(secret);
        async Task<IEnumerable<string>> IpsFor(string query) =>
            (await client.GetFromJsonAsync<ApiPage<ApiSourceDetail>>($"/api/v1/domains/api-sources-filter.example/sources?{query}"))!.Items.Select(source => source.Ip);

        Assert.Equal(["192.0.2.30"], await IpsFor("result=passing"));
        Assert.Equal(["192.0.2.31", "192.0.2.32"], await IpsFor("result=FAILING"));
        Assert.Equal(["192.0.2.32"], await IpsFor("disposition=reject"));
        Assert.Equal(["192.0.2.31"], await IpsFor("disposition=quarantine&spf=pass"));
        Assert.Equal(["192.0.2.30", "192.0.2.31"], await IpsFor("minVolume=10"));
        Assert.Equal(["192.0.2.32"], await IpsFor("ip=.32"));
    }

    [Fact]
    public async Task Organization_ComesFromTheCache_AndFilters_WithPagingCountingMatches()
    {
        await SeedMixedAsync("api-sources-org.example");
        await using (var context = _host.CreateContext())
        {
            context.IpInfos.Add(new IpInfo { Ip = "192.0.2.30", Organization = "Contoso Mail", Country = "GB", Status = IpLookupStatus.Ok, LookedUpUtc = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
        }

        var (_, secret) = await _host.CreateKeyAsync([Permission.DomainsView]);
        using var client = _host.ClientFor(secret);

        var all = await client.GetFromJsonAsync<ApiPage<ApiSourceDetail>>("/api/v1/domains/api-sources-org.example/sources");
        var contoso = await client.GetFromJsonAsync<ApiPage<ApiSourceDetail>>("/api/v1/domains/api-sources-org.example/sources?organization=contoso&pageSize=1");

        Assert.Equal(("Contoso Mail", "GB"), (all!.Items.Single(source => source.Ip == "192.0.2.30").Organization, all.Items.Single(source => source.Ip == "192.0.2.30").Country));
        Assert.Null(all.Items.Single(source => source.Ip == "192.0.2.31").Organization);
        Assert.Equal(1, contoso!.TotalCount);
        Assert.Equal(["192.0.2.30"], contoso.Items.Select(source => source.Ip));
    }

    [Fact]
    public async Task BadFilters_AndAnUnseenDomain()
    {
        await SeedMixedAsync("api-sources-bad.example");
        var (_, secret) = await _host.CreateKeyAsync([Permission.DomainsView]);
        using var client = _host.ClientFor(secret);

        var bad = await client.GetAsync("/api/v1/domains/api-sources-bad.example/sources?result=maybe&days=7&from=2026-01-01");
        var unseen = await client.GetAsync("/api/v1/domains/nowhere-at-all.example/sources");

        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var body = await bad.Content.ReadAsStringAsync();
        Assert.Contains("\"result\"", body);
        Assert.Contains("\"days\"", body);
        Assert.Equal(HttpStatusCode.NotFound, unseen.StatusCode);
    }

    [Fact]
    public async Task Breakdown_GroupsTheSameChecks_AndMarksADomainThatIsntTheFromDomain()
    {
        const string domain = "api-source-auth.example";
        var begin = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var middle = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        await _host.SeedDomainAsync(domain, configure: item =>
        {
            item.Reports.Add(Detailed("google.com", DateTimeOffset.UtcNow.AddDays(-2), begin, middle, Record(20, AuthResult.Fail, AuthResult.Fail, DispositionResult.None,
                Spf("mail.sender.example", "MFrom"))));
            item.Reports.Add(Detailed("yahoo.com", DateTimeOffset.UtcNow.AddDays(-1), middle, end, Record(5, AuthResult.Fail, AuthResult.Fail, DispositionResult.None,
                Spf("mail.sender.example", "MFrom"))));
            item.Reports.Add(Detailed("google.com", DateTimeOffset.UtcNow.AddDays(-1), middle, end, Record(3, AuthResult.Fail, AuthResult.Pass, DispositionResult.None,
                Spf("forward.example", "MFrom"), Dkim(domain, "selector1"))));
            item.Reports.Add(Detailed("microsoft.com", DateTimeOffset.UtcNow.AddDays(-20), begin, middle, Record(8, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject)));
        });
        var (_, secret) = await _host.CreateKeyAsync([Permission.DomainsView]);
        using var client = _host.ClientFor(secret);

        var breakdown = await client.GetFromJsonAsync<ApiSourceBreakdown>($"/api/v1/domains/{domain}/sources/192.0.2.50");
        var week = await client.GetFromJsonAsync<ApiSourceBreakdown>($"/api/v1/domains/{domain}/sources/192.0.2.50?days=7");

        Assert.Equal((36, 3), (breakdown!.MessageCount, breakdown.Groups.Count));
        var busiest = breakdown.Groups[0];
        Assert.Equal(25, busiest.MessageCount);
        Assert.Equal(["google.com", "yahoo.com"], busiest.ReportingOrgs);
        Assert.Equal(begin, busiest.DateRangeBeginUtc);
        Assert.Equal(end, busiest.DateRangeEndUtc);
        Assert.Equal(("Fail", "Fail", "None"), (busiest.Spf, busiest.Dkim, busiest.Disposition));
        var spf = Assert.Single(busiest.AuthDetails);
        Assert.Equal(("Spf", "mail.sender.example", "Pass", "MFrom", false), (spf.Mechanism, spf.Domain, spf.Result, spf.Scope, spf.Aligned));
        Assert.Equal(DispositionResult.Reject.ToString(), breakdown.Groups[1].Disposition);
        var forwarded = breakdown.Groups[2];
        Assert.Equal(("forward.example", false), (forwarded.AuthDetails[0].Domain, forwarded.AuthDetails[0].Aligned));
        Assert.Equal((domain, "selector1", true), (forwarded.AuthDetails[1].Domain, forwarded.AuthDetails[1].Selector, forwarded.AuthDetails[1].Aligned));
        Assert.Equal(28, week!.MessageCount);
        Assert.DoesNotContain(week.Groups, group => group.Disposition == nameof(DispositionResult.Reject));
    }

    [Fact]
    public async Task Breakdown_Is404ForAnUnknownDomainOrIp_And400ForABadRange()
    {
        await _host.SeedDomainAsync("api-source-auth-missing.example", configure: item =>
            item.Reports.Add(Detailed("google.com", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow,
                Record(1, AuthResult.Pass, AuthResult.Pass, DispositionResult.None))));
        var (_, secret) = await _host.CreateKeyAsync([Permission.DomainsView]);
        using var client = _host.ClientFor(secret);

        var unknownDomain = await client.GetAsync("/api/v1/domains/nowhere-at-all.example/sources/192.0.2.50");
        var unknownIp = await client.GetAsync("/api/v1/domains/api-source-auth-missing.example/sources/192.0.2.99");
        var otherDomainsIp = await client.GetAsync("/api/v1/domains/api-source-auth-missing.example/sources/192.0.2.77");
        var badRange = await client.GetAsync("/api/v1/domains/api-source-auth-missing.example/sources/192.0.2.50?days=7&from=2026-01-01");

        Assert.Equal(HttpStatusCode.NotFound, unknownDomain.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownIp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherDomainsIp.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);
        Assert.Contains("\"days\"", await badRange.Content.ReadAsStringAsync());
    }

    private static Report Detailed(string org, DateTimeOffset receivedUtc, DateTimeOffset beginUtc, DateTimeOffset endUtc, ReportRecord record)
    {
        var report = new Report
        {
            ReportingOrg = org, ReportId = Guid.NewGuid().ToString(), DateRangeBeginUtc = beginUtc, DateRangeEndUtc = endUtc,
            RawXml = "<feedback/>", ReceivedUtc = receivedUtc, AuthDetailBackfilledUtc = receivedUtc,
        };
        report.Records.Add(record);
        return report;
    }

    private static ReportRecord Record(int count, AuthResult spf, AuthResult dkim, DispositionResult disposition, params ReportRecordAuthDetail[] details)
    {
        var record = new ReportRecord
        {
            SourceIp = "192.0.2.50", MessageCount = count, Disposition = disposition, SpfResult = spf, DkimResult = dkim, HeaderFrom = "api-source-auth.example",
        };
        record.AuthDetails.AddRange(details);
        return record;
    }

    private static ReportRecordAuthDetail Spf(string domain, string scope) =>
        new() { Mechanism = DmarcAuthMechanism.Spf, Domain = domain, Result = DmarcMechanismResult.Pass, Scope = scope };

    private static ReportRecordAuthDetail Dkim(string domain, string selector) =>
        new() { Mechanism = DmarcAuthMechanism.Dkim, Domain = domain, Result = DmarcMechanismResult.Pass, Selector = selector };
}
