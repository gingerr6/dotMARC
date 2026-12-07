namespace DotMarc.Senders;

/// <summary>One run of the automatic sender review: when it ran, whether it only practised, and how it went. Its
/// <see cref="Items"/> say what it decided, or would have decided, about each sender it looked at.</summary>
public sealed class SenderReviewRun
{
    public int Id { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? FinishedUtc { get; set; }

    /// <summary>"Schedule" for the daily run, otherwise the person who pressed Run now.</summary>
    public required string StartedBy { get; set; }

    /// <summary>True when nothing was saved: the items say what the review would have done.</summary>
    public bool PracticeMode { get; set; }

    public int DomainsChecked { get; set; }
    public int Approved { get; set; }
    public int Forwarders { get; set; }
    public int LeftForReview { get; set; }

    /// <summary>Small senders with nothing passing, set aside as spoofing noise (see SpoofHeuristic). No decision is saved.</summary>
    public int SpoofingNoise { get; set; }

    /// <summary>Why the run stopped early, when it did.</summary>
    public string? Error { get; set; }

    public List<SenderReviewItem> Items { get; set; } = [];
}

/// <summary>What the automatic review did, or would have done, about one unreviewed sender of one domain.</summary>
public sealed class SenderReviewItem
{
    public int Id { get; set; }
    public int SenderReviewRunId { get; set; }
    public int DomainId { get; set; }
    public required string DomainName { get; set; }
    public required string SenderKey { get; set; }
    public required string SenderLabel { get; set; }
    public int Volume { get; set; }

    /// <summary>How much of its mail passed DMARC for the domain: senders that do are delivering mail as the domain now,
    /// so they come first in the list left for a person.</summary>
    public int DmarcPassVolume { get; set; }

    public SenderReviewOutcome Outcome { get; set; }

    /// <summary>"Rules" or "AI": which step of the review reached the outcome.</summary>
    public required string DecidedBy { get; set; }
    public required string Reason { get; set; }

    /// <summary>What the AI said, when it was asked, so the same sender isn't asked about again for a week.</summary>
    public SourceSuggestionVerdict? AiVerdict { get; set; }
    public SenderReviewConfidence? AiConfidence { get; set; }
    public string? AiReason { get; set; }
}

/// <summary>What the automatic review did with a sender. Stored as text, so the names must never change.</summary>
public enum SenderReviewOutcome
{
    Approved,
    Forwarder,

    /// <summary>Not sure enough, or possibly spoofing: left Unreviewed for a person.</summary>
    LeftForReview,

    /// <summary>Small, unrecognised, with nothing passing: set aside as noise. No decision is saved.</summary>
    SpoofingNoise,
}

public static class SenderReviewItems
{
    /// <summary>The order the review page lists a run's senders in. Domains with the most senders left for a person that
    /// are passing DMARC come first, then the domains with the most left; within a domain, senders passing DMARC come
    /// first (they're delivering mail as the domain now), then the busiest.</summary>
    public static List<SenderReviewItem> Prioritise(IEnumerable<SenderReviewItem> items)
    {
        var list = items.ToList();
        var domainRank = list.Where(item => item.Outcome == SenderReviewOutcome.LeftForReview).GroupBy(item => item.DomainName)
            .ToDictionary(group => group.Key, group => (Passing: group.Count(item => item.DmarcPassVolume > 0), Count: group.Count()));
        return list
            .OrderByDescending(item => domainRank.GetValueOrDefault(item.DomainName).Passing)
            .ThenByDescending(item => domainRank.GetValueOrDefault(item.DomainName).Count)
            .ThenBy(item => item.DomainName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(item => item.DmarcPassVolume > 0)
            .ThenByDescending(item => item.Volume)
            .ToList();
    }
}
