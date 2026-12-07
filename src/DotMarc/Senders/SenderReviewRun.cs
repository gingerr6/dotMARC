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
}
