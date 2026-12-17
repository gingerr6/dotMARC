using DotMarc.Data;

namespace DotMarc.Senders;

/// <summary>How a source is described on the Sources pages. A saved decision (approved, or not ours) replaces the
/// forwarder, likely-spoof and misconfigured labels. Until someone decides, a forwarder and a likely spoof are not
/// waiting for review. A misconfigured own sender is: it stays in the unreviewed count.</summary>
public static class SourceReview
{
    public const string LikelySpoofLabel = "Likely spoof";
    public const string ForwarderLabel = "Forwarder";
    public const string SpoofingNoiseLabel = "Spoofing noise";
    public const string MisconfiguredLabel = "Own sender, not set up";

    public static bool CountsAsUnreviewed(SenderIdentity identity, SenderApprovalStatus? decision) =>
        decision is null && (identity.IsMisconfiguredOwnSender || (!identity.IsForwarder && !identity.IsLikelySpoof && !identity.IsSpoofingNoise));

    public static string Label(SenderIdentity identity, SenderApprovalStatus? decision) =>
        decision is not null ? SenderApprovalService.Describe(decision)
        : identity.IsMisconfiguredOwnSender ? MisconfiguredLabel
        : identity.IsForwarder ? ForwarderLabel
        : identity.IsLikelySpoof ? LikelySpoofLabel
        : identity.IsSpoofingNoise ? SpoofingNoiseLabel
        : SenderApprovalService.Describe(null);
}
