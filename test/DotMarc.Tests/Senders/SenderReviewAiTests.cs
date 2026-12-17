using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotMarc.Data;
using DotMarc.Reporting;
using DotMarc.Senders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Senders;

/// <summary>The automatic sender review's AI step: what it sends, how the reply is read, and that only a
/// high-confidence answer decides anything.</summary>
public sealed class SenderReviewAiTests
{
    [Theory]
    [InlineData("""{"verdict":"forwarder","confidence":"high","reason":"Mailing list."}""", SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.High)]
    [InlineData("```json\n{\"verdict\":\"legitimate_service\",\"confidence\":\"medium\",\"reason\":\"x\"}\n```", SourceSuggestionVerdict.LegitimateService, SenderReviewConfidence.Medium)]
    [InlineData("""{"verdict":"misconfigured_sender","confidence":"high","reason":"WP Engine, no domain DKIM."}""", SourceSuggestionVerdict.MisconfiguredSender, SenderReviewConfidence.High)]
    [InlineData("""{"verdict":"likely_spoof","reason":"No confidence given."}""", SourceSuggestionVerdict.LikelySpoof, SenderReviewConfidence.Low)]
    [InlineData("""{"verdict":"unknown","confidence":"certain","reason":"Odd confidence."}""", SourceSuggestionVerdict.Unknown, SenderReviewConfidence.Low)]
    public void Parse_ReadsTheVerdictAndConfidence_AndTreatsAnythingElseAsLow(string content, SourceSuggestionVerdict verdict, SenderReviewConfidence confidence)
    {
        var result = SenderReviewAi.Parse(content);

        Assert.Null(result.Error);
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(confidence, result.Confidence);
    }

    [Theory]
    [InlineData("")]
    [InlineData("It's fine.")]
    [InlineData("""{"verdict":"approve it","confidence":"high"}""")]
    public void Parse_RejectsAReplyItCantRead(string content) => Assert.NotNull(SenderReviewAi.Parse(content).Error);

    [Fact]
    public void HighConfidenceLegitimate_WithDmarcPassing_IsApproved() =>
        Assert.Equal(SenderReviewOutcome.Approved, SenderReviewAi.Decide(Candidate(dmarcPass: 95), Answer(SourceSuggestionVerdict.LegitimateService, SenderReviewConfidence.High)).Outcome);

    [Fact]
    public void HighConfidenceLegitimate_WithDmarcMostlyFailing_IsLeft()
    {
        var decision = SenderReviewAi.Decide(Candidate(dmarcPass: 60), Answer(SourceSuggestionVerdict.LegitimateService, SenderReviewConfidence.High));

        Assert.Null(decision.Outcome);
        Assert.Contains("passed DMARC", decision.Reason);
    }

    [Fact]
    public void HighConfidenceForwarder_IsMarkedAForwarder() =>
        Assert.Equal(SenderReviewOutcome.Forwarder, SenderReviewAi.Decide(Candidate(dmarcPass: 10), Answer(SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.High)).Outcome);

    [Fact]
    public void MisconfiguredSender_IsLeftForAPerson_EvenWhenTheAiIsSure()
    {
        var byVerdict = SenderReviewAi.Decide(Candidate(dmarcPass: 100), Answer(SourceSuggestionVerdict.MisconfiguredSender, SenderReviewConfidence.High));
        var flagged = SenderIdentity.For("23.83.222.74", "smtp.custom-host.example", null, misconfiguredSender: "Not set up.");
        var byDetector = SenderReviewAi.Decide(Candidate(dmarcPass: 0, flagged), Answer(SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.High));

        Assert.Null(byVerdict.Outcome);
        Assert.Null(byDetector.Outcome);
        Assert.Contains("left for a person", byVerdict.Reason);
        Assert.Contains("left for a person", byDetector.Reason);
        Assert.Contains("misconfigured_sender", SenderReviewAi.Instructions);
        Assert.Contains("own DKIM signature to be present", SenderReviewAi.Instructions);
    }

    [Theory]
    [InlineData(SourceSuggestionVerdict.LegitimateService, SenderReviewConfidence.Medium)]
    [InlineData(SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.Low)]
    [InlineData(SourceSuggestionVerdict.LikelySpoof, SenderReviewConfidence.High)]
    [InlineData(SourceSuggestionVerdict.Unknown, SenderReviewConfidence.High)]
    public void AnythingElse_IsLeftForAPerson_WithWhatTheAiSaid(SourceSuggestionVerdict verdict, SenderReviewConfidence confidence)
    {
        var decision = SenderReviewAi.Decide(Candidate(dmarcPass: 100), Answer(verdict, confidence));

        Assert.Null(decision.Outcome);
        Assert.StartsWith("The AI said", decision.Reason);
        Assert.Contains("Because.", decision.Reason);
    }

    [Fact]
    public void AnUnansweredQuestion_IsLeftForAPerson() =>
        Assert.Null(SenderReviewAi.Decide(Candidate(dmarcPass: 100), SenderReviewAiResult.Failed("The suggestion timed out.")).Outcome);

    [Fact]
    public void Facts_CarryOnlyAggregateFields()
    {
        string[] allowed = ["Domain", "Sender", "RecognisedService", "Messages", "DkimAlignedPercent", "SpfAlignedPercent", "DmarcPassPercent", "Servers", "AuthResults", "ReceiverOverrides", "MisconfiguredSender", "MisconfiguredReason"];

        Assert.Equal(allowed.Order(), typeof(SenderReviewFacts).GetProperties().Select(property => property.Name).Order());
        Assert.Equal(["Ip", "HostName", "Owner", "Country", "Messages"], typeof(SenderReviewServer).GetProperties().Select(property => property.Name));
    }

    [Fact]
    public async Task TheClient_SendsTheInstructionsAndFacts_AndReadsTheAnswer()
    {
        string? system = null;
        string? user = null;
        var handler = new StubHandler(async request =>
        {
            var document = await request.Content!.ReadFromJsonAsync<JsonElement>();
            var messages = document.GetProperty("messages").EnumerateArray().ToList();
            system = messages[0].GetProperty("content").GetString();
            user = messages[1].GetProperty("content").GetString();
            var reply = JsonSerializer.Serialize(new { verdict = "forwarder", confidence = "high", reason = "Google Groups list." });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { role = "assistant", content = reply } } } }),
            };
        });
        var client = new OpenAiCompatibleSuggestionClient(new HttpClient(handler), NullLogger<OpenAiCompatibleSuggestionClient>.Instance);

        var result = await client.ReviewSenderAsync("https://models.example/v1", "m", "secret-key", SenderReviewFacts.From(Candidate(dmarcPass: 40), "contoso.com"), CancellationToken.None);

        Assert.Equal((SourceSuggestionVerdict.Forwarder, SenderReviewConfidence.High), (result.Verdict!.Value, result.Confidence!.Value));
        Assert.Equal(SenderReviewAi.Instructions, system);
        Assert.Contains("never likely_spoof", system);
        Assert.Contains("cannot be forged", system);
        Assert.Contains("\"domain\":\"contoso.com\"", user);
        Assert.Contains("\"dmarcPassPercent\":40", user);
        Assert.Contains("mail.lists.example", user);
        Assert.DoesNotContain("secret-key", user);
    }

    private static SenderCandidate Candidate(int dmarcPass, SenderIdentity? identity = null)
    {
        identity ??= SenderIdentity.For("198.51.100.7", "mail.lists.example", "Example Lists");
        var source = new SourceAggregate("198.51.100.7", 100, AuthResult.Fail, AuthResult.Pass, DispositionResult.None, [],
            [new AuthDetailSummary(DmarcAuthMechanism.Dkim, "contoso.com", DmarcMechanismResult.Pass)], null);
        return new SenderCandidate(identity, 100, dmarcPass, 0, dmarcPass, [source],
            new Dictionary<string, string?> { ["198.51.100.7"] = "mail.lists.example" },
            new Dictionary<string, (string? Organization, string? Country)> { ["198.51.100.7"] = ("Example Lists", "GB") });
    }

    private static SenderReviewAiResult Answer(SourceSuggestionVerdict verdict, SenderReviewConfidence confidence) => new(verdict, confidence, "Because.", null);

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
