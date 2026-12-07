using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Demo;
using DotMarc.Notifications;
using DotMarc.Senders;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

    [Fact]
    public async Task TheAi_DecidesWhatTheRulesLeft_AndIsAskedOncePerWeek()
    {
        var domainId = await SeedAsync();
        await ConnectAiAsync();
        var ai = new StubReviewClient(new SenderReviewAiResult(SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.High, "A mailing list passing the domain's mail on.", null));

        var practice = await AiReviewer(ai).RunAsync("tester");
        await SetPracticeModeAsync(false);
        var live = await AiReviewer(ai).RunAsync("tester");

        // Mailchimp went to the rules; only the unknown server went to the AI, once, and the live run reused the answer.
        Assert.Equal(["203.0.113.9"], ai.Asked);
        Assert.Equal(1, practice!.Forwarders);
        Assert.Equal(1, live!.Forwarders);
        await using var context = CreateContext();
        var forwarder = await context.SenderApprovals.SingleAsync(saved => saved.DomainId == domainId && saved.SenderKey == "ip:203.0.113.9");
        Assert.Equal(SenderApprovalStatus.Forwarder, forwarder.Status);
        Assert.True(forwarder.IsAutomatic);
        Assert.Contains("mailing list", forwarder.Reason);
        var item = await context.SenderReviewItems.SingleAsync(saved => saved.SenderReviewRunId == live.Id && saved.SenderKey == "ip:203.0.113.9");
        Assert.Equal("AI", item.DecidedBy);
        Assert.Contains("asked on", item.Reason);
    }

    [Fact]
    public async Task ALowConfidenceAnswer_IsLeft_AndALiveRunRaisesTheAlert()
    {
        await SeedAsync();
        await ConnectAiAsync();
        var ai = new StubReviewClient(new SenderReviewAiResult(SourceSuggestionVerdict.LegitimateService, SenderReviewConfidence.Medium, "Looks like the domain's own server.", null));
        var alerting = new StubAlerting();

        await AiReviewer(ai, alerting).RunAsync("tester");
        Assert.Empty(alerting.Raised); // practice mode raises nothing
        await SetPracticeModeAsync(false);
        var live = await AiReviewer(ai, alerting).RunAsync("tester");

        Assert.Equal(1, live!.LeftForReview);
        var (domain, message) = Assert.Single(alerting.Raised);
        Assert.Equal("contoso.com", domain);
        Assert.Contains("203.0.113.9", message);
        await using var context = CreateContext();
        Assert.False(await context.SenderApprovals.AnyAsync(saved => saved.SenderKey == "ip:203.0.113.9"));
    }

    [Fact]
    public async Task TheDemo_NeverAsksTheAi()
    {
        await SeedAsync();
        await ConnectAiAsync();
        var ai = new StubReviewClient(new SenderReviewAiResult(SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.High, "x", null));

        await AiReviewer(ai, demo: true).RunAsync("tester");

        Assert.Empty(ai.Asked);
    }

    [Fact]
    public async Task SpoofingNoise_IsSetAside_WithoutAskingTheAiOrSavingADecision()
    {
        var domainId = await SeedAsync(extra: [("198.51.100.20", "mail.example.net", 5, AuthResult.Fail, AuthResult.Fail)]);
        await ConnectAiAsync();
        await SetPracticeModeAsync(false);
        var ai = new StubReviewClient(new SenderReviewAiResult(SourceSuggestionVerdict.LegitimateService, SenderReviewConfidence.High, "x", null));

        var run = await AiReviewer(ai).RunAsync("tester");

        Assert.Equal(1, run!.SpoofingNoise);
        Assert.DoesNotContain("198.51.100.20", ai.Asked);
        await using var context = CreateContext();
        var item = await context.SenderReviewItems.SingleAsync(saved => saved.SenderReviewRunId == run.Id && saved.SenderKey == "ip:198.51.100.20");
        Assert.Equal(SenderReviewOutcome.SpoofingNoise, item.Outcome);
        Assert.False(await context.SenderApprovals.AnyAsync(saved => saved.DomainId == domainId && saved.SenderKey == "ip:198.51.100.20"));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task TheAiLimit_IsTheSetting_AndZeroTurnsTheAiStepOff(int limit, int asked)
    {
        await SeedAsync(extra: [("203.0.113.10", "mail2.contoso.com", 30, AuthResult.Pass, AuthResult.Pass)]);
        await ConnectAiAsync();
        await using (var context = CreateContext())
        {
            (await context.SourceSuggestionSettings.SingleAsync()).AutoReviewMaxAiQuestions = limit;
            await context.SaveChangesAsync();
        }

        var ai = new StubReviewClient(new SenderReviewAiResult(SourceSuggestionVerdict.Unknown, SenderReviewConfidence.Low, "Can't tell.", null));
        var run = await AiReviewer(ai).RunAsync("tester");

        Assert.Equal(asked, ai.Asked.Count);
        Assert.Equal(2, run!.LeftForReview);
        await using var read = CreateContext();
        var reasons = await read.SenderReviewItems.Where(item => item.SenderReviewRunId == run.Id && item.Outcome == SenderReviewOutcome.LeftForReview)
            .Select(item => item.Reason).ToListAsync();
        if (limit == 1)
        {
            Assert.Contains(reasons, reason => reason.Contains("limit of 1 questions"));
        }
        else
        {
            Assert.DoesNotContain(reasons, reason => reason.Contains("The AI"));
        }
    }

    private async Task<int> SeedAsync(bool monitored = true, (string Ip, string Host, int Count, AuthResult Dkim, AuthResult Spf)[]? extra = null)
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
                .. (extra ?? []).Select(sender => Record(sender.Ip, sender.Count, sender.Dkim, sender.Spf)),
            ],
        });
        foreach (var sender in extra ?? [])
        {
            context.IpHostNames.Add(new IpHostName { Ip = sender.Ip, HostName = sender.Host, LookedUpUtc = now });
        }

        context.Domains.Add(domain);
        context.IpHostNames.Add(new IpHostName { Ip = "205.201.128.1", HostName = "mail1.mcsv.net", LookedUpUtc = now });
        context.IpHostNames.Add(new IpHostName { Ip = "203.0.113.9", HostName = "mail.contoso.com", LookedUpUtc = now });
        await context.SaveChangesAsync();
        return domain.Id;
    }

    private SenderAutoReviewer AiReviewer(StubReviewClient ai, StubAlerting? alerting = null, bool demo = false)
    {
        var secrets = new FakeSecretStore();
        secrets.Secrets[SourceSuggestionSettings.ApiKeySecretKey] = "the-api-key";
        return new SenderAutoReviewer(new FakeDbContextFactory(_connectionString), NullLogger<SenderAutoReviewer>.Instance, null, ai, secrets, alerting,
            Options.Create(new DemoOptions { Enabled = demo }));
    }

    private async Task ConnectAiAsync()
    {
        await using var context = CreateContext();
        var settings = await context.SourceSuggestionSettings.SingleAsync();
        settings.Enabled = true;
        settings.Endpoint = "https://models.example/v1";
        settings.Model = "test-model";
        settings.ApiKeyConfigured = true;
        await context.SaveChangesAsync();
    }

    private sealed class StubReviewClient(SenderReviewAiResult answer) : ISenderReviewClient
    {
        public List<string> Asked { get; } = [];

        public Task<SenderReviewAiResult> ReviewSenderAsync(string endpoint, string model, string apiKey, SenderReviewFacts facts, CancellationToken cancellationToken)
        {
            Asked.Add(facts.Sender);
            return Task.FromResult(answer);
        }
    }

    private sealed class StubAlerting : IAlertingService
    {
        public List<(string Domain, string Message)> Raised { get; } = [];

        public Task RaiseSendersNeedReviewAsync(string domainName, string message, CancellationToken cancellationToken = default)
        {
            Raised.Add((domainName, message));
            return Task.CompletedTask;
        }

        public Task CheckPinnedDomainsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResolveDomainAlertAsync(string domainName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task HandleTlsrptReportAsync(string domainName, long failedSessionCount, IReadOnlyList<string> failureTypes, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task FlagUnexpectedActivityForNullRoutedDomainAsync(string domainName, DotMarc.Reporting.ReasonBreakdown reasonBreakdown, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RaiseClientReportFailedAsync(int groupId, string groupName, string periodLabel, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResolveClientReportFailedAsync(int groupId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RaisePsaConnectionLostAsync(DotMarc.Psa.PsaKind psa, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResolvePsaConnectionLostAsync(DotMarc.Psa.PsaKind psa, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
