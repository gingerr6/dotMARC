using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Senders;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Senders;

[Collection("Postgres")]
public sealed class SenderAutoReviewerTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public SenderAutoReviewerTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        (_connectionString, _cleanup) = await _fixture.CreateDatabaseAsync();
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_cleanup is not null)
        {
            await _cleanup.DisposeAsync();
        }
    }

    private DotMarcDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);

    private SenderAutoReviewer Reviewer() => new(new FakeDbContextFactory(_connectionString), NullLogger<SenderAutoReviewer>.Instance);

    [Fact]
    public async Task PracticeMode_RecordsWhatItWouldDo_AndSavesNothing()
    {
        var domainId = await SeedAsync();

        var run = await Reviewer().RunAsync("tester");

        Assert.NotNull(run);
        Assert.True(run.PracticeMode);
        await using var context = CreateContext();
        Assert.Empty(await context.SenderApprovals.Where(approval => approval.DomainId == domainId && approval.IsAutomatic).ToListAsync());
        var items = await context.SenderReviewItems.Where(item => item.SenderReviewRunId == run.Id).ToListAsync();
        Assert.Contains(items, item => item is { SenderKey: "mailchimp", Outcome: SenderReviewOutcome.Approved, DecidedBy: "Rules" });
        Assert.Contains(items, item => item is { SenderLabel: "203.0.113.9", Outcome: SenderReviewOutcome.LeftForReview });
        Assert.Equal((1, 0), (run.Approved, run.Forwarders));
    }

    [Fact]
    public async Task OutOfPracticeMode_SavesAnAutomaticExplainedAuditedApproval()
    {
        var domainId = await SeedAsync();
        await SetPracticeModeAsync(false);

        var run = await Reviewer().RunAsync(SenderAutoReviewer.ScheduleStarter);

        Assert.NotNull(run);
        Assert.False(run.PracticeMode);
        await using var context = CreateContext();
        var approval = await context.SenderApprovals.SingleAsync(saved => saved.DomainId == domainId && saved.SenderKey == "mailchimp");
        Assert.Equal(SenderApprovalStatus.Approved, approval.Status);
        Assert.True(approval.IsAutomatic);
        Assert.Equal(SenderApprovalService.AutomaticReviewer, approval.DecidedBy);
        Assert.Contains("DKIM", approval.Reason);
        var audit = await context.AuditEntries.SingleAsync(entry => entry.Action == AuditActions.DomainSenderReviewed);
        Assert.Contains("Automatically marked Mailchimp as approved", audit.Summary);
        Assert.False(await context.SenderApprovals.AnyAsync(saved => saved.SenderKey == "ip:203.0.113.9"));
    }

    [Fact]
    public async Task APersonsDecision_IsNeverReplaced_AndNothingIsMarkedNotOurs()
    {
        var domainId = await SeedAsync();
        await SetPracticeModeAsync(false);
        await using (var context = CreateContext())
        {
            // Someone looked at Mailchimp and decided it isn't theirs; the review must leave that alone.
            await SenderApprovalService.SetAsync(context, TestActors.Admin, domainId, "mailchimp", SenderApprovalStatus.NotOurs);
        }

        var run = await Reviewer().RunAsync("tester");
        var second = await Reviewer().RunAsync("tester");

        await using var read = CreateContext();
        var approval = await read.SenderApprovals.SingleAsync(saved => saved.DomainId == domainId && saved.SenderKey == "mailchimp");
        Assert.Equal(SenderApprovalStatus.NotOurs, approval.Status);
        Assert.False(approval.IsAutomatic);
        Assert.DoesNotContain(await read.SenderReviewItems.ToListAsync(), item => item.SenderKey == "mailchimp");
        Assert.False(await read.SenderApprovals.AnyAsync(saved => saved.IsAutomatic && saved.Status == SenderApprovalStatus.NotOurs));
        Assert.Equal(0, second!.Approved);
    }

    [Fact]
    public async Task AnUnmonitoredDomain_IsNotReviewed()
    {
        var domainId = await SeedAsync(monitored: false);
        await SetPracticeModeAsync(false);

        var run = await Reviewer().RunAsync("tester");

        Assert.Equal(0, run!.DomainsChecked);
        await using var context = CreateContext();
        Assert.False(await context.SenderApprovals.AnyAsync(saved => saved.DomainId == domainId));
    }

    [Fact]
    public async Task OnlyTheNewestRuns_AreKept()
    {
        await SeedAsync();
        await using (var context = CreateContext())
        {
            for (var i = 0; i < SenderAutoReviewer.RunsKept + 5; i++)
            {
                context.SenderReviewRuns.Add(new SenderReviewRun { StartedBy = "old", StartedUtc = DateTimeOffset.UtcNow.AddDays(-100 + i) });
            }

            await context.SaveChangesAsync();
        }

        await Reviewer().RunAsync("tester");

        await using var read = CreateContext();
        Assert.Equal(SenderAutoReviewer.RunsKept, await read.SenderReviewRuns.CountAsync());
        Assert.True(await read.SenderReviewRuns.AnyAsync(run => run.StartedBy == "tester"));
    }

    private async Task<int> SeedAsync(bool monitored = true)
    {
        await using var context = CreateContext();
        var now = DateTimeOffset.UtcNow;
        var domain = new Domain { Name = "contoso.com", IsMonitored = monitored, FirstSeenUtc = now.AddDays(-60) };
        domain.Reports.Add(new Report
        {
            ReportingOrg = "google.com", ReportId = Guid.NewGuid().ToString(), RawXml = "<feedback/>", ReceivedUtc = now.AddDays(-1),
            DateRangeBeginUtc = now.AddDays(-2), DateRangeEndUtc = now.AddDays(-1),
            Records =
            [
                Record("205.201.128.1", 120, AuthResult.Pass, AuthResult.Fail),
                Record("203.0.113.9", 40, AuthResult.Pass, AuthResult.Pass),
            ],
        });
        context.Domains.Add(domain);
        context.IpHostNames.Add(new IpHostName { Ip = "205.201.128.1", HostName = "mail1.mcsv.net", LookedUpUtc = now });
        context.IpHostNames.Add(new IpHostName { Ip = "203.0.113.9", HostName = "mail.contoso.com", LookedUpUtc = now });
        await context.SaveChangesAsync();
        return domain.Id;
    }

    private async Task SetPracticeModeAsync(bool on)
    {
        await using var context = CreateContext();
        var settings = await context.SourceSuggestionSettings.SingleAsync();
        settings.AutoReviewPracticeMode = on;
        await context.SaveChangesAsync();
    }

    private static ReportRecord Record(string ip, int count, AuthResult dkim, AuthResult spf) => new()
    {
        SourceIp = ip, MessageCount = count, DkimResult = dkim, SpfResult = spf, HeaderFrom = "contoso.com", Disposition = DispositionResult.None,
    };
}
