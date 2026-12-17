using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotMarc.Senders;

/// <summary>Asks an OpenAI-compatible chat endpoint about one sender the rules couldn't decide. Implementations send
/// only <see cref="SenderReviewFacts"/> and change nothing themselves.</summary>
public interface ISenderReviewClient
{
    Task<SenderReviewAiResult> ReviewSenderAsync(string endpoint, string model, string apiKey, SenderReviewFacts facts, CancellationToken cancellationToken);
}

/// <summary>One sender's aggregate facts for the AI step: the same kind of thing the Sources tab shows, and the same
/// kind Suggest sends. No message content, no report XML, no other domains' data. DkimAlignedPercent is the share of
/// mail whose DKIM passed aligned with the domain: the domain's own signature, which cannot be forged.</summary>
public sealed record SenderReviewFacts(
    string Domain,
    string Sender,
    bool RecognisedService,
    int Messages,
    int DkimAlignedPercent,
    int SpfAlignedPercent,
    int DmarcPassPercent,
    IReadOnlyList<SenderReviewServer> Servers,
    IReadOnlyList<string> AuthResults,
    IReadOnlyList<string> ReceiverOverrides,
    bool MisconfiguredSender,
    string? MisconfiguredReason)
{
    internal const int MaxServers = 5;
    internal const int MaxAuthResults = 20;

    public static SenderReviewFacts From(SenderCandidate candidate, string domainName) => new(
        domainName,
        candidate.Identity.Label,
        candidate.Identity.IsService,
        candidate.Volume,
        Percent(candidate.DkimAlignedPassVolume, candidate.Volume),
        Percent(candidate.SpfAlignedPassVolume, candidate.Volume),
        Percent(candidate.DmarcPassVolume, candidate.Volume),
        candidate.Sources.OrderByDescending(source => source.Volume).Take(MaxServers).Select(source => new SenderReviewServer(
            source.SourceIp,
            candidate.HostNames.GetValueOrDefault(source.SourceIp),
            candidate.Owners.TryGetValue(source.SourceIp, out var owner) ? owner.Organization : null,
            candidate.Owners.TryGetValue(source.SourceIp, out var place) ? place.Country : null,
            source.Volume)).ToList(),
        candidate.Sources.SelectMany(source => source.AuthDetails)
            .Select(detail => $"{detail.Mechanism.ToString().ToLowerInvariant()} {detail.Domain}: {detail.Result.ToString().ToLowerInvariant()}")
            .Distinct().Take(MaxAuthResults).ToList(),
        candidate.Sources.SelectMany(source => source.OverrideReasonTypes).Select(type => type.ToString()).Distinct().ToList(),
        candidate.Identity.IsMisconfiguredOwnSender,
        candidate.Identity.MisconfiguredReason);

    private static int Percent(int part, int whole) => whole == 0 ? 0 : (int)Math.Round(100.0 * part / whole);
}

public sealed record SenderReviewServer(string Ip, string? HostName, string? Owner, string? Country, int Messages);

/// <summary>What the AI said about a sender, or why it couldn't say. Nothing is saved from this directly: the reviewer
/// decides what to do with it (see <see cref="SenderReviewAi.Decide"/>).</summary>
public sealed record SenderReviewAiResult(SourceSuggestionVerdict? Verdict, SenderReviewConfidence? Confidence, string? Reason, string? Error)
{
    public static SenderReviewAiResult Failed(string error) => new(null, null, null, error);
}

/// <summary>How sure the AI said it was. Stored as text, so the names must never change.</summary>
public enum SenderReviewConfidence
{
    Low,
    Medium,
    High,
}

/// <summary>The AI step's prompt, how its reply is read, and what the reviewer may do with an answer.</summary>
public static class SenderReviewAi
{
    /// <summary>The share of a sender's mail that must pass DMARC before the AI's "legitimate service" can approve it.</summary>
    public const double DmarcShareNeeded = 0.9;

    public const string Instructions =
        "You help review the senders in a domain's DMARC aggregate reports for an IT managed service provider. " +
        "You are given one sender of the domain in the domain field: its name (a recognised email service, or an IP address), " +
        "how many messages it sent in 30 days, what share passed DKIM and SPF aligned with the domain and passed DMARC, " +
        "its busiest servers (IP, reverse DNS name, network owner, country), the raw SPF and DKIM results, and any reasons receivers gave for overriding the policy. " +
        "You are not given message content. " +
        "Reply with JSON only, no markdown, in this shape: " +
        "{\"verdict\":\"legitimate_service\"|\"forwarder\"|\"likely_spoof\"|\"misconfigured_sender\"|\"unknown\",\"confidence\":\"high\"|\"medium\"|\"low\",\"reason\":\"one sentence\"}. " +
        "legitimate_service means a server or email service that sends this domain's own mail and was set up for it. " +
        "forwarder means the domain's own mail being passed on by someone else's server: an auto-forward, an alias, or a mailing list. " +
        "Forwarded mail usually fails SPF, may keep a passing DKIM signature, and comes from mailbox providers, mailing list services or forwarding services. " +
        "A forwarder requires the domain's own DKIM signature to be present, either passing or broken on the way. " +
        "With no domain DKIM signature at all, and SPF passing for a third-party platform's envelope domain, it is misconfigured_sender: the domain's own service that isn't set up, not a forwarder. " +
        "It is likely_spoof only when nothing suggests a real platform. " +
        "A passing DKIM signature from the domain itself, or from a subdomain of it, cannot be forged, so such mail is never likely_spoof. " +
        "When SPF fails and that signature passed, the mail is usually a forwarder or a service sending for the domain. " +
        "An envelope domain that belongs to someone else, whose mail filter relayed the message, points to forwarder only when that signature is present. " +
        "misconfiguredSender and misconfiguredReason are the app's own reading of that missing setup. " +
        "likely_spoof means mail that was probably forged. unknown means you cannot tell. " +
        "Use high confidence only when the facts clearly show it; when in doubt, say medium or low, or unknown. " +
        "Never call a sender legitimate_service when little of its mail passes DMARC for the domain. " +
        "An SPF domain other than the domain field is the envelope (bounce) domain; a DKIM domain other than it is the domain that signed. " +
        "The reason is one concise sentence that a technician can check.";

    /// <summary>What the reviewer does with the AI's answer. Only a high-confidence answer decides anything: a
    /// legitimate service whose mail passes DMARC is approved, a forwarder is marked as one. A misconfigured sender,
    /// and any answer about a source the detector already flagged as the domain's own sender that isn't set up, is
    /// left for a person: it is not approved and not marked as a forwarder. Everything else, including any spoof
    /// verdict, is left for a person too.</summary>
    public static SenderReviewDecision Decide(SenderCandidate candidate, SenderReviewAiResult result)
    {
        if (result.Error is { } error)
        {
            return new(null, $"The AI couldn't be asked ({error.TrimEnd('.')}), so it's left for a person.");
        }

        var said = $"The AI said {Describe(result.Verdict)} ({Describe(result.Confidence)} confidence): {result.Reason}";
        if (result.Confidence != SenderReviewConfidence.High)
        {
            return new(null, said);
        }

        if (candidate.Identity.IsMisconfiguredOwnSender || result.Verdict == SourceSuggestionVerdict.MisconfiguredSender)
        {
            return new(null, $"{said} It's left for a person: this looks like the domain's own sender that isn't set up for DMARC, so it isn't approved or marked as a forwarder.");
        }

        return result.Verdict switch
        {
            SourceSuggestionVerdict.LegitimateService when candidate.DmarcPassShare >= DmarcShareNeeded => new(SenderReviewOutcome.Approved, said),
            SourceSuggestionVerdict.LegitimateService => new(null,
                $"{said} But only {candidate.DmarcPassShare:P0} of its mail passed DMARC, so it's left for a person."),
            SourceSuggestionVerdict.Forwarder => new(SenderReviewOutcome.Forwarder, said),
            _ => new(null, said),
        };
    }

    public static string Describe(SourceSuggestionVerdict? verdict) => verdict switch
    {
        SourceSuggestionVerdict.LegitimateService => "legitimate service",
        SourceSuggestionVerdict.Forwarder => "forwarder",
        SourceSuggestionVerdict.LikelySpoof => "likely spoof",
        SourceSuggestionVerdict.MisconfiguredSender => "own sender, not set up",
        _ => "unknown",
    };

    public static string Describe(SenderReviewConfidence? confidence) => confidence?.ToString().ToLowerInvariant() ?? "no";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Unreadable = "The AI provider's reply couldn't be read.";

    public static SenderReviewAiResult Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content) || OpenAiCompatibleSuggestionClient.ExtractJson(content) is not { } json)
        {
            return SenderReviewAiResult.Failed(Unreadable);
        }

        Reply? reply;
        try
        {
            reply = JsonSerializer.Deserialize<Reply>(json, Json);
        }
        catch (JsonException)
        {
            return SenderReviewAiResult.Failed(Unreadable);
        }

        var verdict = reply?.Verdict?.Trim().ToLowerInvariant() switch
        {
            "legitimate_service" or "legitimate service" => SourceSuggestionVerdict.LegitimateService,
            "forwarder" => SourceSuggestionVerdict.Forwarder,
            "likely_spoof" or "likely spoof" => SourceSuggestionVerdict.LikelySpoof,
            "misconfigured_sender" or "misconfigured sender" => SourceSuggestionVerdict.MisconfiguredSender,
            "unknown" => SourceSuggestionVerdict.Unknown,
            _ => (SourceSuggestionVerdict?)null,
        };
        if (verdict is null)
        {
            return SenderReviewAiResult.Failed(Unreadable);
        }

        // A missing or unrecognised confidence counts as low: it never lets the AI decide.
        var confidence = reply?.Confidence?.Trim().ToLowerInvariant() switch
        {
            "high" => SenderReviewConfidence.High,
            "medium" => SenderReviewConfidence.Medium,
            _ => SenderReviewConfidence.Low,
        };
        var reason = string.Join(' ', (reply?.Reason ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return new SenderReviewAiResult(verdict, confidence, OpenAiCompatibleSuggestionClient.LimitReason(reason), null);
    }

    private sealed record Reply(
        [property: JsonPropertyName("verdict")] string? Verdict,
        [property: JsonPropertyName("confidence")] string? Confidence,
        [property: JsonPropertyName("reason")] string? Reason);
}
