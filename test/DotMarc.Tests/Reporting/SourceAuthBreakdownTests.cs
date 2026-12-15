using DotMarc.Data;
using DotMarc.Reporting;
using Xunit;

namespace DotMarc.Tests.Reporting;

public class SourceAuthBreakdownTests
{
    private static readonly DateTimeOffset Day1 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day2 = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day3 = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day4 = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    private static SourceAuthInput Row(
        string org, DateTimeOffset begin, DateTimeOffset end, int count, AuthResult spf, AuthResult dkim,
        DispositionResult disposition, string headerFrom, params SourceAuthCheckInput[] checks) =>
        new("203.0.113.10", org, begin, end, count, disposition, spf, dkim, headerFrom, checks);

    private static SourceAuthCheckInput Spf(string domain, DmarcMechanismResult result, string? scope) =>
        new(DmarcAuthMechanism.Spf, domain, result, null, scope);

    private static SourceAuthCheckInput Dkim(string domain, DmarcMechanismResult result, string? selector) =>
        new(DmarcAuthMechanism.Dkim, domain, result, selector, null);

    [Fact]
    public void Group_CombinesTheSameChecks_AcrossReportersAndDates()
    {
        var groups = SourceAuthBreakdown.Group(
        [
            Row("google.com", Day1, Day2, 20, AuthResult.Fail, AuthResult.Fail, DispositionResult.None, "farmington.example",
                Spf("mail1.sender.example", DmarcMechanismResult.Pass, "MFrom")),
            Row("Yahoo", Day2, Day3, 5, AuthResult.Fail, AuthResult.Fail, DispositionResult.None, "Farmington.example",
                Spf("MAIL1.sender.example", DmarcMechanismResult.Pass, "mfrom")),
        ]);

        var group = Assert.Single(groups);
        Assert.Equal(25, group.MessageCount);
        Assert.Equal(Day1, group.DateRangeBeginUtc);
        Assert.Equal(Day3, group.DateRangeEndUtc);
        Assert.Equal(["google.com", "Yahoo"], group.ReportingOrgs);
        Assert.Equal("farmington.example", group.HeaderFrom);
        var check = Assert.Single(group.Checks);
        Assert.Equal(("mail1.sender.example", DmarcMechanismResult.Pass, "MFrom", false), (check.Domain, check.Result, check.Scope, check.Aligned));
        Assert.True(SourceAuthBreakdown.ShouldHighlight(group, check));
    }

    [Fact]
    public void Group_KeepsADifferentDisposition_AndADifferentSignature_Apart()
    {
        var groups = SourceAuthBreakdown.Group(
        [
            Row("google.com", Day1, Day2, 3, AuthResult.Fail, AuthResult.Pass, DispositionResult.None, "farmington.example",
                Spf("forward.example", DmarcMechanismResult.Pass, "MFrom"),
                Dkim("farmington.example", DmarcMechanismResult.Pass, "selector1")),
            Row("google.com", Day2, Day3, 9, AuthResult.Fail, AuthResult.Pass, DispositionResult.Reject, "farmington.example",
                Dkim("farmington.example", DmarcMechanismResult.Pass, "selector1"),
                Spf("forward.example", DmarcMechanismResult.Pass, "MFrom")),
            Row("google.com", Day3, Day4, 4, AuthResult.Fail, AuthResult.Pass, DispositionResult.None, "farmington.example",
                Spf("forward.example", DmarcMechanismResult.Pass, "MFrom"),
                Dkim("farmington.example", DmarcMechanismResult.Pass, "selector2")),
        ]);

        Assert.Equal([9, 4, 3], groups.Select(group => group.MessageCount));
        Assert.Equal(DispositionResult.Reject, groups[0].Disposition);
        Assert.Equal("selector2", groups[1].Checks.Single(check => check.Mechanism == DmarcAuthMechanism.Dkim).Selector);
        var passed = groups[2];
        Assert.Equal([DmarcAuthMechanism.Spf, DmarcAuthMechanism.Dkim], passed.Checks.Select(check => check.Mechanism));
        Assert.False(passed.Checks[0].Aligned);
        Assert.True(passed.Checks[1].Aligned);
        Assert.True(SourceAuthBreakdown.ShouldHighlight(passed, passed.Checks[0]));
        Assert.False(SourceAuthBreakdown.ShouldHighlight(passed, passed.Checks[1]));
    }

    [Fact]
    public void Group_OrdersEnvelopeBeforeHelo_AndDoesNotBlameHeloWhenTheEnvelopeIsThere()
    {
        var group = Assert.Single(SourceAuthBreakdown.Group(
        [
            Row("google.com", Day1, Day2, 2, AuthResult.Pass, AuthResult.Pass, DispositionResult.None, "contoso.example",
                Spf("smtp.contoso.net", DmarcMechanismResult.Pass, "Helo"),
                Spf("contoso.example", DmarcMechanismResult.Pass, "MFrom"),
                Dkim("news.contoso.example", DmarcMechanismResult.Pass, "s1")),
        ]));

        Assert.Equal(["MFrom", "Helo", null], group.Checks.Select(check => check.Scope));
        Assert.False(SourceAuthBreakdown.ShouldHighlight(group, group.Checks[0]));
        Assert.False(SourceAuthBreakdown.ShouldHighlight(group, group.Checks[1]));
        Assert.False(SourceAuthBreakdown.ShouldHighlight(group, group.Checks[2]));

        var heloOnly = Assert.Single(SourceAuthBreakdown.Group(
        [
            Row("google.com", Day1, Day2, 1, AuthResult.Fail, AuthResult.Fail, DispositionResult.None, "contoso.example",
                Spf("smtp.contoso.net", DmarcMechanismResult.Pass, "Helo")),
        ]));
        Assert.True(SourceAuthBreakdown.ShouldHighlight(heloOnly, Assert.Single(heloOnly.Checks)));
    }

    [Fact]
    public void Group_KeepsARecordThatReportedNoChecks()
    {
        var group = Assert.Single(SourceAuthBreakdown.Group(
        [
            Row("google.com", Day1, Day2, 6, AuthResult.Fail, AuthResult.Fail, DispositionResult.Quarantine, "contoso.example"),
            Row("google.com", Day2, Day3, 1, AuthResult.Fail, AuthResult.Fail, DispositionResult.Quarantine, "contoso.example"),
        ]));

        Assert.Equal(7, group.MessageCount);
        Assert.Empty(group.Checks);
    }

    [Theory]
    [InlineData("contoso.example", "contoso.example", true)]
    [InlineData("contoso.example", "news.contoso.example", true)]
    [InlineData("mail.contoso.example", "contoso.example", true)]
    [InlineData("Contoso.Example.", "contoso.example", true)]
    [InlineData("notcontoso.example", "contoso.example", false)]
    [InlineData("mail.sender.example", "contoso.example", false)]
    [InlineData("", "contoso.example", false)]
    [InlineData("contoso.example", " ", false)]
    public void AlignsWithHeaderFrom_AcceptsTheSameDomainOrASubdomainEitherWay(string check, string headerFrom, bool aligned)
    {
        Assert.Equal(aligned, DomainStatistics.AlignsWithHeaderFrom(check, headerFrom));
    }
}
