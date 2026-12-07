using DotMarc.Data;
using DotMarc.Senders;
using Xunit;

namespace DotMarc.Tests.Senders;

/// <summary>The rules step of the automatic sender review, how it groups a domain's senders, and when it runs.</summary>
public sealed class SenderAutoReviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AServiceSigningAsTheDomain_IsApproved()
    {
        var decision = SenderReviewRules.Decide(Candidate(Mailchimp(), volume: 100, dkimPass: 95, spfPass: 0), "contoso.com");

        Assert.Equal(SenderReviewOutcome.Approved, decision.Outcome);
        Assert.Contains("Mailchimp", decision.Reason);
        Assert.Contains("95%", decision.Reason);
        Assert.Contains("contoso.com", decision.Reason);
    }

    [Fact]
    public void AServicePassingOnlySpf_IsLeftForAPerson()
    {
        // Any Microsoft 365 customer passes the same SPF include, so SPF alone can't prove it's this domain's tenant.
        var decision = SenderReviewRules.Decide(Candidate(Microsoft365(), volume: 100, dkimPass: 10, spfPass: 100), "contoso.com");

        Assert.Null(decision.Outcome);
        Assert.Contains("SPF only", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AServiceJustUnderTheDkimShare_IsLeftForAPerson() =>
        Assert.Null(SenderReviewRules.Decide(Candidate(Mailchimp(), volume: 100, dkimPass: 89, spfPass: 0), "contoso.com").Outcome);

    [Fact]
    public void AServiceFailingDmarc_IsLeftForAPerson() =>
        Assert.Null(SenderReviewRules.Decide(Candidate(Mailchimp(), volume: 40, dkimPass: 0, spfPass: 0), "contoso.com").Outcome);

    [Theory]
    [InlineData(100, 100)]
    [InlineData(5, 0)]
    public void AnUnrecognisedServer_IsNeverDecidedByTheRules(int dkimPass, int spfPass) =>
        // Even full DKIM alignment from an unknown server can be the domain's mail forwarded on: a person or the AI decides.
        Assert.Null(SenderReviewRules.Decide(Candidate(SenderIdentity.For("203.0.113.9", null, null), volume: 100, dkimPass, spfPass), "contoso.com").Outcome);

    [Fact]
    public void TheRules_NeverDecideNotOursOrForwarder()
    {
        var identities = new[] { Mailchimp(), Microsoft365(), SenderIdentity.For("198.51.100.7", null, null) };
        foreach (var identity in identities)
        {
            foreach (var (dkim, spf) in new[] { (0, 0), (50, 50), (100, 0), (0, 100), (100, 100) })
            {
                var outcome = SenderReviewRules.Decide(Candidate(identity, 100, dkim, spf), "contoso.com").Outcome;
                Assert.True(outcome is null or SenderReviewOutcome.Approved, $"{identity.Label} {dkim}/{spf} gave {outcome}");
            }
        }
    }

    [Fact]
    public void AServicesIps_AreOneSender_AndUnknownIpsStaySeparate()
    {
        var domain = new Domain { Name = "contoso.com" };
        Report[] reports =
        [
            Report(Record("205.201.128.1", 60, AuthResult.Pass, AuthResult.Fail), Record("205.201.128.2", 40, AuthResult.Pass, AuthResult.Pass),
                Record("203.0.113.9", 3, AuthResult.Fail, AuthResult.Fail)),
        ];
        var hostNames = new Dictionary<string, IpHostName>
        {
            ["205.201.128.1"] = new() { Ip = "205.201.128.1", HostName = "mail1.mcsv.net", LookedUpUtc = Now },
            ["205.201.128.2"] = new() { Ip = "205.201.128.2", HostName = "mail2.mcsv.net", LookedUpUtc = Now },
        };

        var candidates = SenderCandidateBuilder.Build(domain, reports, hostNames, new Dictionary<string, IpInfo>(), []);

        var mailchimp = Assert.Single(candidates, candidate => candidate.Identity.IsService);
        Assert.Equal("Mailchimp", mailchimp.Identity.Label);
        Assert.Equal(100, mailchimp.Volume);
        Assert.Equal(100, mailchimp.DkimAlignedPassVolume);
        Assert.Equal(40, mailchimp.SpfAlignedPassVolume);
        Assert.Equal(2, mailchimp.Sources.Count);
        var unknown = Assert.Single(candidates, candidate => !candidate.Identity.IsService);
        Assert.Equal("203.0.113.9", unknown.Identity.Label);
        Assert.Equal(SenderReviewOutcome.Approved, SenderReviewRules.Decide(mailchimp, domain.Name).Outcome);
    }

    [Fact]
    public void ASmallNamedServerFailingEverything_IsSpoofingNoise_NotSpoofing_AndNotUnreviewed()
    {
        var spoof = SpoofHeuristic.Assess(new SpoofEvidence("198.51.100.20", 12, AnyAlignedPass: false, "mail.example.net", HostNameResolved: true, ListedOnBlocklist: false, "contoso.com"));
        var identity = SenderIdentity.For("198.51.100.20", "mail.example.net", null, null, spoof);

        Assert.False(spoof.IsLikelySpoof);
        Assert.True(spoof.IsNoise);
        Assert.True(identity.IsSpoofingNoise);
        Assert.False(identity.IsLikelySpoof);
        Assert.Contains("Spoofing noise", identity.SpoofReason);
        Assert.False(SourceReview.CountsAsUnreviewed(identity, null));
        Assert.Equal(SourceReview.SpoofingNoiseLabel, SourceReview.Label(identity, null));
        // A decision someone saves still wins.
        Assert.Equal("Approved", SourceReview.Label(identity, SenderApprovalStatus.Approved));
    }

    [Theory]
    [InlineData(12, true, false)] // some of it passes: comes back for review
    [InlineData(51, false, false)] // too much to wave through
    [InlineData(50, false, true)]
    public void SpoofingNoise_IsOnlySmallSourcesWithNothingPassing(int volume, bool anyPass, bool noise)
    {
        var spoof = SpoofHeuristic.Assess(new SpoofEvidence("198.51.100.20", volume, anyPass, "mail.example.net", HostNameResolved: true, ListedOnBlocklist: false, "contoso.com"));

        Assert.Equal(noise, spoof.IsNoise);
        Assert.Equal(noise, SenderIdentity.For("198.51.100.20", "mail.example.net", null, null, spoof).IsSpoofingNoise);
    }

    [Fact]
    public void ARecognisedServiceOrAForwarder_IsNeverNoise()
    {
        var spoof = SpoofHeuristic.Assess(new SpoofEvidence("205.201.128.1", 3, false, "mail1.mcsv.net", true, false, "contoso.com"));

        Assert.False(SenderIdentity.For("205.201.128.1", "mail1.mcsv.net", null, null, spoof).IsSpoofingNoise);
        Assert.False(SenderIdentity.For("198.51.100.20", "mail.example.net", null, "Forwarded by a mailing list.", spoof).IsSpoofingNoise);
    }

    [Theory]
    [InlineData("mail.contoso.com", "contoso.com")] // the domain's own server, not set up yet
    [InlineData("smtp.contoso.co.uk", "shop.contoso.co.uk")] // same organisation, different subdomain
    public void AFailingServerInTheDomainsOwnOrganisation_IsNeverNoise(string host, string domain) =>
        Assert.False(SpoofHeuristic.Assess(new SpoofEvidence("198.51.100.20", 12, false, host, true, false, domain)).IsNoise);

    [Fact]
    public void ASenderWhoseNameIsntKnownYet_OrWithNoDomain_IsNeverNoise()
    {
        Assert.False(SpoofHeuristic.Assess(new SpoofEvidence("198.51.100.20", 12, false, null, HostNameResolved: false, false, "contoso.com")).IsNoise);
        Assert.False(SpoofHeuristic.Assess(new SpoofEvidence("198.51.100.20", 12, false, "mail.example.net", true, false, DomainName: null)).IsNoise);
    }

    [Fact]
    public void TheList_PutsPassingSendersAndTheirDomainsFirst()
    {
        SenderReviewItem Left(string domain, string sender, int volume, int passing) => new()
        {
            DomainName = domain, SenderKey = sender, SenderLabel = sender, Volume = volume, DmarcPassVolume = passing,
            Outcome = SenderReviewOutcome.LeftForReview, DecidedBy = "AI", Reason = "x",
        };

        var ordered = SenderReviewItems.Prioritise(
        [
            Left("aaa.example", "big-failing", 900, 0),
            Left("aaa.example", "small-failing", 10, 0),
            Left("zzz.example", "failing", 500, 0),
            Left("zzz.example", "passing", 20, 20),
        ]).Select(item => $"{item.DomainName}/{item.SenderLabel}");

        Assert.Equal(["zzz.example/passing", "zzz.example/failing", "aaa.example/big-failing", "aaa.example/small-failing"], ordered);
    }

    [Theory]
    [InlineData("2026-12-07T02:59:00Z", null, false)] // before 03:00
    [InlineData("2026-12-07T03:00:00Z", null, true)] // never run
    [InlineData("2026-12-07T09:00:00Z", "2026-12-07T03:05:00Z", false)] // already ran today
    [InlineData("2026-12-07T03:15:00Z", "2026-12-06T03:05:00Z", true)] // ran yesterday
    [InlineData("2026-07-07T02:30:00Z", "2026-07-06T02:05:00Z", true)] // summer: 03:30 in the UK
    [InlineData("2026-07-07T01:30:00Z", "2026-07-06T02:05:00Z", false)] // summer: 02:30 in the UK
    public void TheDailyRun_IsDueOnceADayAfterThreeUkTime(string now, string? lastRun, bool due) =>
        Assert.Equal(due, SenderAutoReviewScheduler.IsDue(DateTimeOffset.Parse(now), lastRun is null ? null : DateTimeOffset.Parse(lastRun)));

    private static SenderIdentity Mailchimp() => SenderIdentity.For("205.201.128.1", "mail1.mcsv.net", null);

    private static SenderIdentity Microsoft365() => SenderIdentity.For("40.92.90.30", "mail-vi1eur05olkn2030.outbound.protection.outlook.com", null);

    private static SenderCandidate Candidate(SenderIdentity identity, int volume, int dkimPass, int spfPass) =>
        new(identity, volume, dkimPass, spfPass, Math.Max(dkimPass, spfPass), [], new Dictionary<string, string?>(),
            new Dictionary<string, (string? Organization, string? Country)>());

    private static Report Report(params ReportRecord[] records) => new()
    {
        ReportingOrg = "google.com", ReportId = Guid.NewGuid().ToString(), RawXml = "<feedback/>", ReceivedUtc = Now.AddDays(-1),
        Records = records.ToList(),
    };

    private static ReportRecord Record(string ip, int count, AuthResult dkim, AuthResult spf) => new()
    {
        SourceIp = ip, MessageCount = count, DkimResult = dkim, SpfResult = spf, HeaderFrom = "contoso.com",
        Disposition = dkim == AuthResult.Pass || spf == AuthResult.Pass ? DispositionResult.None : DispositionResult.Quarantine,
    };
}
