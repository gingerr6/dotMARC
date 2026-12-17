using DotMarc.Data;
using DotMarc.MtaSts;
using DotMarc.Reporting;
using DotMarc.Senders;
using Xunit;

namespace DotMarc.Tests.Senders;

public sealed class ForwardingDetectorTests
{
    private static ForwardingEvidence Mail(int count, string? envelope, params (string Domain, DmarcMechanismResult Result)[] dkim) =>
        new(count, "contoso.com", AuthResult.Fail, envelope is null ? [] : [envelope], dkim, []);

    [Fact]
    public void A_broken_signature_of_the_domains_is_forwarding()
    {
        var reason = ForwardingDetector.Detect(1, [Mail(1, "contoso.com", ("contoso.com", DmarcMechanismResult.Fail))]);

        Assert.StartsWith("Its mail carries the domain's own DKIM signature, broken on the way", reason);
    }

    [Fact]
    public void An_intact_signature_with_the_domains_envelope_is_forwarding()
    {
        var reason = ForwardingDetector.Detect(5, [Mail(5, "contoso.com", ("contoso.com", DmarcMechanismResult.Pass))]);

        Assert.StartsWith("Its mail carries the domain's own DKIM signature and envelope sender", reason);
    }

    [Fact]
    public void An_intact_signature_with_a_services_envelope_is_a_sender_not_forwarding()
    {
        // A service sending for the domain directly: its own bounce address, the domain's DKIM.
        Assert.Null(ForwardingDetector.Detect(5, [Mail(5, "bounces.mailer.example", ("contoso.com", DmarcMechanismResult.Pass))]));
    }

    [Fact]
    public void Mail_with_no_signature_of_the_domains_is_not_forwarding()
    {
        Assert.Null(ForwardingDetector.Detect(3, [Mail(3, "contoso.com", ("attacker.example", DmarcMechanismResult.Pass)), Mail(0, "contoso.com")]));
        Assert.Null(ForwardingDetector.Detect(3, [Mail(3, "contoso.com", ("contoso.com", DmarcMechanismResult.None))]));
    }

    [Fact]
    public void Receivers_saying_so_is_forwarding()
    {
        var reported = new ForwardingEvidence(2, "contoso.com", AuthResult.Fail, [], [], [DmarcPolicyOverrideType.MailingList]);

        Assert.Equal("Receivers reported this mail as forwarded.", ForwardingDetector.Detect(2, [reported]));
    }

    [Fact]
    public void It_takes_most_of_the_sources_mail()
    {
        var forwarded = Mail(4, "contoso.com", ("contoso.com", DmarcMechanismResult.Fail));

        Assert.Null(ForwardingDetector.Detect(10, [forwarded, Mail(6, "contoso.com")]));
        Assert.NotNull(ForwardingDetector.Detect(8, [forwarded, Mail(4, "contoso.com")]));
    }

    [Fact]
    public void A_signature_from_a_subdomain_counts_as_the_domains()
    {
        Assert.NotNull(ForwardingDetector.Detect(1, [Mail(1, null, ("mail.contoso.com", DmarcMechanismResult.Fail))]));
    }

    [Fact]
    public void A_recipient_filter_that_re_signs_is_forwarding()
    {
        // bcdr.co.uk mailed someone at acl-it.co.uk. SiteGround's filter (185.56.87.6, PTR
        // delivery.antispam.mailspamprotection.com) rewrote the envelope to acl-it.co.uk and added its own DKIM,
        // leaving BCDR's signature intact. Policy SPF fails; the envelope SPF check passes for the recipient.
        var relayed = FilterMail(("antispam.mailspamprotection.com", DmarcMechanismResult.Pass), ("bcdr.co.uk", DmarcMechanismResult.Pass));

        var reason = ForwardingDetector.Detect(1, [relayed], "delivery.antispam.mailspamprotection.com");

        Assert.StartsWith("Its mail carries the domain's own DKIM signature, re-sent by the recipient's mail filter", reason);
        Assert.Empty(ForwardingDetector.EnvelopeDomainsToCheck([relayed], "delivery.antispam.mailspamprotection.com"));
    }

    [Fact]
    public void A_softfail_for_the_recipients_envelope_is_the_same_forwarder()
    {
        // The same mail from 2600:1901:101:b::2, except SPF for acl-it.co.uk was a softfail. Policy SPF is still not
        // a pass, and the envelope domain is still not the From domain.
        var relayed = FilterMail(("antispam.mailspamprotection.com", DmarcMechanismResult.Pass), ("bcdr.co.uk", DmarcMechanismResult.Pass));

        Assert.NotNull(ForwardingDetector.Detect(1, [relayed], "delivery.antispam.mailspamprotection.com."));
    }

    [Fact]
    public void A_recipient_filter_whose_mx_matches_the_source_is_forwarding()
    {
        // No second signature: the sending server is still the envelope domain's own inbound filter.
        var relayed = FilterMail(("bcdr.co.uk", DmarcMechanismResult.Pass));
        var mx = new Dictionary<string, IReadOnlyList<string>>
        {
            ["acl-it.co.uk"] = ["mx10.antispam.mailspamprotection.com", "mx20.antispam.mailspamprotection.com", "mx30.antispam.mailspamprotection.com"],
        };

        var reason = ForwardingDetector.Detect(1, [relayed], "delivery.antispam.mailspamprotection.com", mx);

        Assert.StartsWith("Its mail carries the domain's own DKIM signature, re-sent by the recipient's mail filter", reason);
        Assert.Equal(["acl-it.co.uk"], ForwardingDetector.EnvelopeDomainsToCheck([relayed], "delivery.antispam.mailspamprotection.com"));
    }

    [Fact]
    public void An_esp_with_its_own_bounce_domain_and_no_relay_evidence_is_not_forwarding()
    {
        var sent = Mail(5, "bounces.mailer.example", ("contoso.com", DmarcMechanismResult.Pass), ("sign.example.net", DmarcMechanismResult.Pass));
        var mx = new Dictionary<string, IReadOnlyList<string>> { ["bounces.mailer.example"] = ["mx.other.example"] };

        Assert.Null(ForwardingDetector.Detect(5, [sent], "smtp.mailer.example", mx));
        Assert.Equal(["bounces.mailer.example"], ForwardingDetector.EnvelopeDomainsToCheck([sent], "smtp.mailer.example"));
    }

    [Fact]
    public void A_failing_relay_signature_does_not_count()
    {
        var sent = FilterMail(("antispam.mailspamprotection.com", DmarcMechanismResult.Fail), ("bcdr.co.uk", DmarcMechanismResult.Pass));

        Assert.Null(ForwardingDetector.Detect(1, [sent], "delivery.antispam.mailspamprotection.com"));
    }

    [Fact]
    public void Two_unrelated_names_under_co_uk_do_not_match()
    {
        var sent = new ForwardingEvidence(1, "contoso.com", AuthResult.Fail, ["elsewhere.example"],
            [("contoso.com", DmarcMechanismResult.Pass), ("bar.co.uk", DmarcMechanismResult.Pass)], []);

        Assert.Null(ForwardingDetector.Detect(1, [sent], "foo.co.uk"));
        Assert.NotNull(ForwardingDetector.Detect(1, [new ForwardingEvidence(1, "contoso.com", AuthResult.Fail, ["elsewhere.example"],
            [("contoso.com", DmarcMechanismResult.Pass), ("b.foo.co.uk", DmarcMechanismResult.Pass)], [])], "a.foo.co.uk"));
    }

    [Fact]
    public async Task Mx_lookups_are_only_for_candidates_cached_and_capped()
    {
        ForwardingMxLookup.ClearCache();
        var relayed = FilterMail(("antispam.mailspamprotection.com", DmarcMechanismResult.Pass), ("bcdr.co.uk", DmarcMechanismResult.Pass));
        var needsMx = FilterMail(("bcdr.co.uk", DmarcMechanismResult.Pass));
        var passed = new ForwardingEvidence(1, "bcdr.co.uk", AuthResult.Pass, ["bcdr.co.uk"], [("bcdr.co.uk", DmarcMechanismResult.Pass)], []);
        var lookup = new RecordingMxLookup(new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["acl-it.co.uk"] = ["mx10.antispam.mailspamprotection.com"],
            ["one.example"] = ["mx.one.example"],
            ["two.example"] = ["mx.two.example"],
            ["three.example"] = ["mx.three.example"],
        });

        Assert.Empty(ForwardingDetector.EnvelopeDomainsToCheck([relayed, passed], "delivery.antispam.mailspamprotection.com"));

        var first = await ForwardingMxLookup.LookupAsync(lookup, ForwardingDetector.EnvelopeDomainsToCheck([needsMx], "delivery.antispam.mailspamprotection.com"), CancellationToken.None);
        var second = await ForwardingMxLookup.LookupAsync(lookup, ["acl-it.co.uk"], CancellationToken.None, maxLookups: 0);

        Assert.Equal(["acl-it.co.uk"], lookup.Asked);
        Assert.Equal("mx10.antispam.mailspamprotection.com", Assert.Single(second.Hosts["acl-it.co.uk"]));
        Assert.Equal(0, second.LookupsMade);
        Assert.Equal(1, first.LookupsMade);

        ForwardingMxLookup.ClearCache();
        lookup.Asked.Clear();
        var capped = await ForwardingMxLookup.LookupAsync(lookup, ["one.example", "two.example", "three.example"], CancellationToken.None, maxLookups: 2);
        Assert.Equal(2, capped.LookupsMade);
        Assert.Equal(2, lookup.Asked.Count);
        Assert.False(capped.Hosts.ContainsKey("three.example"));

        ForwardingMxLookup.ClearCache();
        var failing = new ThrowingMxLookup();
        var failed = await ForwardingMxLookup.LookupAsync(failing, ["acl-it.co.uk"], CancellationToken.None);
        var remembered = await ForwardingMxLookup.LookupAsync(failing, ["acl-it.co.uk"], CancellationToken.None);
        Assert.Empty(failed.Hosts["acl-it.co.uk"]);
        Assert.Equal(1, failing.Calls);
        Assert.Equal(0, remembered.LookupsMade);
    }

    [Fact]
    public void Own_dkim_and_dmarc_are_derived_from_the_aggregate_results()
    {
        var bcdr = new AuthDetailSummary[]
        {
            new(DmarcAuthMechanism.Dkim, "antispam.mailspamprotection.com", DmarcMechanismResult.Pass),
            new(DmarcAuthMechanism.Dkim, "bcdr.co.uk", DmarcMechanismResult.Pass),
            new(DmarcAuthMechanism.Spf, "acl-it.co.uk", DmarcMechanismResult.Pass),
        };
        var forged = new AuthDetailSummary[] { new(DmarcAuthMechanism.Dkim, "attacker.example", DmarcMechanismResult.Pass) };

        Assert.True(SourceSuggestionFacts.HasOwnDkimPass("bcdr.co.uk", bcdr));
        Assert.True(SourceSuggestionFacts.HasOwnDkimPass("bcdr.co.uk", [new(DmarcAuthMechanism.Dkim, "mail.bcdr.co.uk", DmarcMechanismResult.Pass)]));
        Assert.False(SourceSuggestionFacts.HasOwnDkimPass("bcdr.co.uk", forged));
        Assert.Equal("Pass", SourceSuggestionFacts.DmarcOf("Fail", "Pass", ownDkimPassed: true));
        Assert.Equal("Pass", SourceSuggestionFacts.DmarcOf("Fail", "Fail", ownDkimPassed: true));
        Assert.Equal("Fail", SourceSuggestionFacts.DmarcOf("Fail", "Fail", ownDkimPassed: false));
    }

    private static ForwardingEvidence FilterMail(params (string Domain, DmarcMechanismResult Result)[] dkim) =>
        new(1, "bcdr.co.uk", AuthResult.Fail, ["acl-it.co.uk"], dkim, []);

    private sealed class ThrowingMxLookup : IMxHostsLookup
    {
        public int Calls { get; private set; }

        public Task<List<string>> LookupAsync(string domainName, CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("dns failed");
        }
    }

    private sealed class RecordingMxLookup(Dictionary<string, string[]> hosts) : IMxHostsLookup
    {
        public List<string> Asked { get; } = [];

        public Task<List<string>> LookupAsync(string domainName, CancellationToken cancellationToken)
        {
            Asked.Add(domainName);
            return Task.FromResult(hosts.TryGetValue(domainName, out var found) ? found.ToList() : []);
        }
    }

    [Fact]
    public void A_recognised_service_is_never_taken_for_a_detected_forwarder()
    {
        var identity = SenderIdentity.For("40.92.90.30", "mail-vi1eur05.outbound.protection.outlook.com", "Microsoft Corporation", "Receivers reported this mail as forwarded.");

        Assert.False(identity.IsForwarder);
        Assert.Null(identity.ForwardingReason);
        Assert.True(SenderIdentity.For("203.0.113.9", null, null, "Receivers reported this mail as forwarded.").IsForwarder);
    }
}
