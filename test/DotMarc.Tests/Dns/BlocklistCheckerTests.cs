using System.Net;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Tests.Internal;
using Microsoft.Extensions.Options;
using Xunit;

namespace DotMarc.Tests.Dns;

public sealed class BlocklistCheckerTests
{
    private const string DqsKey = "aip7yig6sahg6ehsohn5shco3z";

    private sealed class FakeResolver : IDnsblResolver
    {
        public Dictionary<string, string[]> Answers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Queried { get; } = [];

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string name, CancellationToken cancellationToken)
        {
            Queried.Add(name);
            return Task.FromResult<IReadOnlyList<IPAddress>>(Answers.TryGetValue(name, out var answers) ? answers.Select(IPAddress.Parse).ToArray() : []);
        }
    }

    private readonly FakeTxtRecordLookup _txt = new();
    private readonly FakeMxHostsLookup _mx = new();
    private readonly FakeResolver _resolver = new();

    private BlocklistChecker Checker(string? dqsKey = null) =>
        new(_txt, _mx, _resolver, Options.Create(new BlocklistOptions { DqsKey = dqsKey }));

    [Fact]
    public async Task A_listed_spf_address_is_reported()
    {
        _txt.TxtByName["contoso.com"] = ["v=spf1 ip4:203.0.113.5 ip4:198.51.100.0/24 include:spf.protection.outlook.com -all"];
        _resolver.Answers["5.113.0.203.zen.spamhaus.org"] = ["127.0.0.2"];

        var result = await Checker().CheckAsync("contoso.com", [], CancellationToken.None);

        Assert.Equal(BlocklistStatus.Listed, result.Status);
        Assert.Contains("203.0.113.5 (in SPF) on Spamhaus ZEN", result.Detail);
        Assert.DoesNotContain(_resolver.Queried, name => name.Contains("198.51.100"));
    }

    [Fact]
    public async Task A_refused_query_is_not_a_listing()
    {
        _txt.TxtByName["contoso.com"] = ["v=spf1 ip4:203.0.113.5 -all"];
        _resolver.Answers["5.113.0.203.zen.spamhaus.org"] = ["127.255.255.254"];

        var result = await Checker().CheckAsync("contoso.com", [], CancellationToken.None);

        Assert.Equal(BlocklistStatus.Clear, result.Status);
        Assert.DoesNotContain("Listed:", result.Detail);
        Assert.Contains("Spamhaus ZEN refused", result.Detail);
        Assert.Contains("couldn't be checked", result.Detail);
        Assert.Contains("Set Blocklists__DqsKey", result.Detail);
    }

    [Fact]
    public async Task Own_mail_servers_and_approved_senders_are_checked_but_providers_are_not()
    {
        _mx.HostsByDomain["contoso.com"] = ["contoso-com.mail.protection.outlook.com", "mail.contoso.com"];
        _resolver.Answers["mail.contoso.com"] = ["203.0.113.25"];

        var result = await Checker().CheckAsync("contoso.com", ["198.51.100.7"], CancellationToken.None);

        Assert.Equal(BlocklistStatus.Clear, result.Status);
        Assert.DoesNotContain("contoso-com.mail.protection.outlook.com", _resolver.Queried);
        Assert.Contains("25.113.0.203.zen.spamhaus.org", _resolver.Queried);
        Assert.Contains("7.100.51.198.zen.spamhaus.org", _resolver.Queried);
        Assert.StartsWith("Checked 2 address(es)", result.Detail);
    }

    [Fact]
    public async Task Nothing_of_its_own_is_nothing_to_check()
    {
        _txt.TxtByName["contoso.com"] = ["v=spf1 include:_spf.google.com ip4:10.0.0.1 -all"];
        _mx.HostsByDomain["contoso.com"] = ["aspmx.l.google.com"];

        var result = await Checker().CheckAsync("contoso.com", [], CancellationToken.None);

        Assert.Equal(BlocklistStatus.NothingToCheck, result.Status);
    }

    [Theory]
    [InlineData("127.0.0.2")]
    [InlineData("127.0.0.3")]
    [InlineData("127.0.0.4")]
    [InlineData("127.0.0.9")]
    [InlineData("127.0.0.10")]
    [InlineData("127.0.0.11")]
    [InlineData("127.0.0.30")]
    public void A_zen_listing_code_is_listed(string answer) =>
        Assert.Equal(BlocklistChecker.Listing.Listed, BlocklistChecker.Classify([IPAddress.Parse(answer)]));

    [Theory]
    [InlineData("127.255.255.250")]
    [InlineData("127.255.255.251")]
    [InlineData("127.255.255.252")]
    [InlineData("127.255.255.253")]
    [InlineData("127.255.255.254")]
    [InlineData("127.255.255.255")]
    public void A_spamhaus_error_code_is_a_refusal_not_a_listing(string answer) =>
        Assert.Equal(BlocklistChecker.Listing.Refused, BlocklistChecker.Classify([IPAddress.Parse(answer)]));

    [Theory]
    [InlineData("127.0.1.2")]
    [InlineData("10.1.2.3")]
    public void A_non_listing_answer_is_not_listed(string answer) =>
        Assert.Equal(BlocklistChecker.Listing.NotListed, BlocklistChecker.Classify([IPAddress.Parse(answer)]));

    [Fact]
    public void A_refusal_in_the_same_answer_as_a_listing_is_not_listed() =>
        Assert.Equal(BlocklistChecker.Listing.Refused, BlocklistChecker.Classify([IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.255.255.254")]));

    [Theory]
    [InlineData(null, "5.113.0.203.zen.spamhaus.org")]
    [InlineData("", "5.113.0.203.zen.spamhaus.org")]
    [InlineData("   ", "5.113.0.203.zen.spamhaus.org")]
    [InlineData(DqsKey, "5.113.0.203." + DqsKey + ".zen.dq.spamhaus.net")]
    [InlineData("  " + DqsKey + "  ", "5.113.0.203." + DqsKey + ".zen.dq.spamhaus.net")]
    [InlineData("AIP7YIG6SAHG6EHSOHN5SHCO3Z", "5.113.0.203." + DqsKey + ".zen.dq.spamhaus.net")]
    [InlineData("not a key", "5.113.0.203.zen.spamhaus.org")]
    [InlineData(DqsKey + ".zen.dq.spamhaus.net", "5.113.0.203.zen.spamhaus.org")]
    public void Spamhaus_query_name_uses_the_dqs_zone_only_for_a_usable_key(string? dqsKey, string expected) =>
        Assert.Equal(expected, BlocklistChecker.QueryName("203.0.113.5", BlocklistChecker.SpamhausPublicZone, dqsKey));

    [Fact]
    public void Other_lists_ignore_the_dqs_key() =>
        Assert.Equal("5.113.0.203.bl.spamcop.net", BlocklistChecker.QueryName("203.0.113.5", "bl.spamcop.net", DqsKey));

    [Fact]
    public async Task A_dqs_key_is_queried_on_the_dqs_zone_and_a_listing_there_is_reported()
    {
        _txt.TxtByName["contoso.com"] = ["v=spf1 ip4:203.0.113.5 -all"];
        _resolver.Answers[$"5.113.0.203.{DqsKey}.zen.dq.spamhaus.net"] = ["127.0.0.4"];

        var result = await Checker(DqsKey).CheckAsync("contoso.com", [], CancellationToken.None);

        Assert.Equal(BlocklistStatus.Listed, result.Status);
        Assert.Contains("203.0.113.5 (in SPF) on Spamhaus ZEN", result.Detail);
        Assert.Contains($"5.113.0.203.{DqsKey}.zen.dq.spamhaus.net", _resolver.Queried);
        Assert.DoesNotContain("5.113.0.203.zen.spamhaus.org", _resolver.Queried);
        Assert.Contains("5.113.0.203.bl.spamcop.net", _resolver.Queried);
    }

    [Fact]
    public async Task A_refused_dqs_query_is_still_not_a_listing()
    {
        _txt.TxtByName["contoso.com"] = ["v=spf1 ip4:203.0.113.5 -all"];
        _resolver.Answers[$"5.113.0.203.{DqsKey}.zen.dq.spamhaus.net"] = ["127.255.255.250"];

        var result = await Checker(DqsKey).CheckAsync("contoso.com", [], CancellationToken.None);

        Assert.Equal(BlocklistStatus.Clear, result.Status);
        Assert.DoesNotContain("Listed:", result.Detail);
        Assert.Contains("couldn't be checked", result.Detail);
        Assert.Contains("Confirm Blocklists__DqsKey", result.Detail);
        Assert.DoesNotContain("Set Blocklists__DqsKey", result.Detail);
    }

    [Fact]
    public async Task An_unusable_dqs_key_falls_back_to_the_public_mirror()
    {
        _txt.TxtByName["contoso.com"] = ["v=spf1 ip4:203.0.113.5 -all"];
        _resolver.Answers["5.113.0.203.zen.spamhaus.org"] = ["127.255.255.254"];

        var result = await Checker("not a key").CheckAsync("contoso.com", [], CancellationToken.None);

        Assert.Contains("5.113.0.203.zen.spamhaus.org", _resolver.Queried);
        Assert.Contains("isn't a single DNS label", result.Detail);
        Assert.Equal(BlocklistStatus.Clear, result.Status);
    }
}
