using DotMarc.Data;
using DotMarc.Senders;
using Xunit;

namespace DotMarc.Tests.Senders;

public sealed class MisconfiguredSenderDetectorTests
{
    private const string FarmingtonReason =
        "Looks like the domain's own sender that isn't set up for DMARC: WP Engine passed SPF for its own envelope domain (mail1.wpengine.com) but the mail wasn't signed with the domain's DKIM. Set the service up to sign as farmington.co.uk (or send through the domain's own mail system) rather than approving it.";

    [Fact]
    public void Farmington_WordPressOnWpEngine_IsTheDomainsOwnSenderNotSetUp()
    {
        var mail = Failed("farmington.co.uk", "mail1.wpengine.com", dkim: []);

        var reason = MisconfiguredSenderDetector.Detect(2, "goldenrod.ash.relay.mailchannels.net", [mail]);

        Assert.Equal(FarmingtonReason, reason);
    }

    [Fact]
    public void A_forwarded_message_with_the_domains_own_dkim_is_not_misconfigured()
    {
        var broken = Failed("farmington.co.uk", "mail1.wpengine.com", [("farmington.co.uk", DmarcMechanismResult.Fail)]);
        var intact = Failed("contoso.com", "bounces.mailer.example", [("contoso.com", DmarcMechanismResult.Pass)]);

        Assert.Null(MisconfiguredSenderDetector.Detect(2, "goldenrod.ash.relay.mailchannels.net", [broken]));
        Assert.Null(MisconfiguredSenderDetector.Detect(5, "mail.lists.example", [intact]));
    }

    [Fact]
    public void A_fully_aligned_esp_is_not_misconfigured()
    {
        var aligned = new MisconfiguredEvidence(10, "contoso.com", AuthResult.Pass, AuthResult.Pass,
            [new SpfAuthResult("contoso.com", DmarcMechanismResult.Pass, "mfrom")],
            [("contoso.com", DmarcMechanismResult.Pass)]);

        Assert.Null(MisconfiguredSenderDetector.Detect(10, "o1.ptr.sendgrid.net", [aligned]));
    }

    [Fact]
    public void A_third_party_signature_only_still_flags_when_the_envelope_is_a_known_platform()
    {
        var mail = Failed("farmington.co.uk", "mail1.wpengine.com", [("mailchannels.net", DmarcMechanismResult.Pass)]);

        Assert.Equal(FarmingtonReason, MisconfiguredSenderDetector.Detect(2, "goldenrod.ash.relay.mailchannels.net", [mail]));
    }

    [Fact]
    public void A_random_domain_passing_its_own_spf_stays_a_likely_spoof_or_noise()
    {
        var mail = Failed("contoso.com", "attacker.example", dkim: []);
        var residential = "203-0-113-9.hsd1.example.net";

        Assert.Null(MisconfiguredSenderDetector.Detect(2, residential, [mail]));

        var spoof = SpoofHeuristic.Assess(new SpoofEvidence("203.0.113.9", 2, false, residential, true, false, "contoso.com"));
        var identity = SenderIdentity.For("203.0.113.9", residential, "Example ISP", spoof: spoof);

        Assert.True(identity.IsLikelySpoof);
        Assert.False(identity.IsMisconfiguredOwnSender);
        Assert.Equal(SourceReview.LikelySpoofLabel, SourceReview.Label(identity, null));

        // The same shape from a named server that isn't a known platform is spoofing noise, not this.
        var named = "smtp.attacker.example";
        Assert.Null(MisconfiguredSenderDetector.Detect(2, named, [Failed("contoso.com", "attacker.example", [])]));
        var noise = SpoofHeuristic.Assess(new SpoofEvidence("198.51.100.8", 2, false, named, true, false, "contoso.com"));
        var noisy = SenderIdentity.For("198.51.100.8", named, "Attacker Hosting", spoof: noise);
        Assert.True(noisy.IsSpoofingNoise);
        Assert.Equal(SourceReview.SpoofingNoiseLabel, SourceReview.Label(noisy, null));
    }

    [Fact]
    public void Ptr_alignment_alone_is_not_enough_but_a_known_service_on_that_name_is()
    {
        var ownSpf = Failed("contoso.com", "bounce.attacker.example", []);

        Assert.Null(MisconfiguredSenderDetector.Detect(2, "mail.attacker.example", [ownSpf]));

        var outlook = Failed("farmington.co.uk", "bounce.outlook.com", []);
        var reason = MisconfiguredSenderDetector.Detect(2, "mail-x.outbound.protection.outlook.com", [outlook]);

        Assert.NotNull(reason);
        Assert.Contains("Microsoft 365", reason);
        Assert.Contains("bounce.outlook.com", reason);
    }

    [Fact]
    public void A_helo_pass_is_not_the_envelope()
    {
        var helo = new MisconfiguredEvidence(2, "farmington.co.uk", AuthResult.Fail, AuthResult.Fail,
            [new SpfAuthResult("mail1.wpengine.com", DmarcMechanismResult.Pass, "helo")], []);

        Assert.Null(MisconfiguredSenderDetector.Detect(2, "goldenrod.ash.relay.mailchannels.net", [helo]));
    }

    [Fact]
    public void It_takes_at_least_half_the_sources_mail()
    {
        var bad = Failed("farmington.co.uk", "mail1.wpengine.com", []);
        var other = new MisconfiguredEvidence(6, "farmington.co.uk", AuthResult.Pass, AuthResult.Pass, [], [("farmington.co.uk", DmarcMechanismResult.Pass)]);

        Assert.Null(MisconfiguredSenderDetector.Detect(10, "goldenrod.ash.relay.mailchannels.net", [bad with { MessageCount = 4 }, other]));
        Assert.NotNull(MisconfiguredSenderDetector.Detect(8, "goldenrod.ash.relay.mailchannels.net", [bad with { MessageCount = 4 }, other with { MessageCount = 4 }]));
    }

    [Fact]
    public void It_takes_precedence_over_spoofing_noise_and_a_saved_decision_replaces_it()
    {
        var reason = MisconfiguredSenderDetector.Detect(2, "smtp.custom-host.example", [Failed("farmington.co.uk", "mail1.wpengine.com", [])]);
        var spoof = SpoofHeuristic.Assess(new SpoofEvidence("23.83.222.74", 2, false, "smtp.custom-host.example", true, false, "farmington.co.uk"));
        Assert.True(spoof.IsNoise);

        var hidden = SenderIdentity.For("23.83.222.74", "smtp.custom-host.example", "Custom Hosting", spoof: spoof);
        var shown = SenderIdentity.For("23.83.222.74", "smtp.custom-host.example", "Custom Hosting", spoof: spoof, misconfiguredSender: reason);

        Assert.True(hidden.IsSpoofingNoise);
        Assert.Equal(SourceReview.SpoofingNoiseLabel, SourceReview.Label(hidden, null));
        Assert.False(SourceReview.CountsAsUnreviewed(hidden, null));

        Assert.True(shown.IsMisconfiguredOwnSender);
        Assert.False(shown.IsSpoofingNoise);
        Assert.False(shown.IsLikelySpoof);
        Assert.False(shown.IsForwarder);
        Assert.Equal(SourceReview.MisconfiguredLabel, SourceReview.Label(shown, null));
        Assert.True(SourceReview.CountsAsUnreviewed(shown, null));
        Assert.Equal("Not ours", SourceReview.Label(shown, SenderApprovalStatus.NotOurs));
        Assert.False(SourceReview.CountsAsUnreviewed(shown, SenderApprovalStatus.NotOurs));

        var farmington = SenderIdentity.For("23.83.222.74", "goldenrod.ash.relay.mailchannels.net", "MailChannels Corporation", spoof: spoof, misconfiguredSender: reason);
        Assert.Equal("MailChannels", farmington.Label);
        Assert.True(farmington.IsMisconfiguredOwnSender);
        Assert.Equal(SourceReview.MisconfiguredLabel, SourceReview.Label(farmington, null));

        var candidate = new SenderCandidate(shown, 2, 0, 0, 0, [], new Dictionary<string, string?>(), new Dictionary<string, (string?, string?)>());
        Assert.Null(SenderReviewRules.Decide(candidate, "farmington.co.uk").Outcome);
    }

    private static MisconfiguredEvidence Failed(string headerFrom, string envelope, (string Domain, DmarcMechanismResult Result)[] dkim) =>
        new(2, headerFrom, AuthResult.Fail, AuthResult.Fail, [new SpfAuthResult(envelope, DmarcMechanismResult.Pass, "mfrom")], dkim);
}
