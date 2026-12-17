namespace DotMarc.Senders;

/// <summary>Who a source is, for approving it: a recognised service (every IP it sends from at once), or else the one
/// IP. Key is what SenderApproval stores. A forwarder (see KnownSender.IsForwarder) and a likely spoof (see
/// SpoofHeuristic) count as reviewed until someone decides otherwise. A source the domain itself sends through that
/// isn't set up for DMARC (see MisconfiguredSenderDetector) does not: it stays for a person. A saved decision replaces
/// all of them.</summary>
public sealed record SenderIdentity(string Key, string Label, bool IsService, bool IsForwarder = false, bool IsLikelySpoof = false)
{
    private const string IpPrefix = "ip:";

    /// <summary>Why an unrecognised IP was taken for a forwarder from its mail (see ForwardingDetector); null for a
    /// known forwarding service, which says so by name, and for everything else.</summary>
    public string? ForwardingReason { get; init; }

    /// <summary>Why an unrecognised IP looks like spoofing or spoofing noise (see SpoofHeuristic). Null when it doesn't,
    /// and when a forwarder, a misconfigured sender, or a recognised service took the source instead.</summary>
    public string? SpoofReason { get; init; }

    /// <summary>A small unrecognised IP with nothing passing SPF or DKIM for the domain (see SpoofHeuristic): set aside
    /// like a likely spoof, so it doesn't wait for review, but labelled as noise. It is never a saved decision.</summary>
    public bool IsSpoofingNoise { get; init; }

    /// <summary>The domain's own mail from a platform that passed SPF for its envelope but didn't sign with the
    /// domain's DKIM (see MisconfiguredSenderDetector). It still needs a person. A saved decision replaces it.</summary>
    public bool IsMisconfiguredOwnSender { get; init; }

    /// <summary>Why <see cref="IsMisconfiguredOwnSender"/> is set. Null when it isn't.</summary>
    public string? MisconfiguredReason { get; init; }

    /// <summary>detectedForwarding is ForwardingDetector's verdict on the IP's mail. It only applies to an IP that isn't a
    /// recognised service: a service such as Microsoft 365 is one approval for all its addresses, and some of its mail
    /// being forwarded through it doesn't make the rest of it a forwarder's. spoof is the same idea for mail that
    /// looks forged. misconfiguredSender is MisconfiguredSenderDetector's verdict. It wins over detected forwarding and
    /// over the spoof heuristic, including spoofing noise, because that mail is the domain's own and still needs a
    /// person. A recognised service ignores forwarding and spoof, but not this.</summary>
    public static SenderIdentity For(string ip, string? hostName, string? organization, string? detectedForwarding = null, SpoofAssessment? spoof = null, string? misconfiguredSender = null)
    {
        if (misconfiguredSender is not null)
        {
            return KnownSenders.Recognise(hostName, organization, ip) is { } known
                ? new SenderIdentity(known.Key, known.Name, IsService: true) { IsMisconfiguredOwnSender = true, MisconfiguredReason = misconfiguredSender }
                : new SenderIdentity(IpPrefix + ip, ip, IsService: false) { IsMisconfiguredOwnSender = true, MisconfiguredReason = misconfiguredSender };
        }

        return KnownSenders.Recognise(hostName, organization, ip) is { } service
            ? new SenderIdentity(service.Key, service.Name, IsService: true, service.IsForwarder)
            : new SenderIdentity(IpPrefix + ip, ip, IsService: false, IsForwarder: detectedForwarding is not null,
                IsLikelySpoof: detectedForwarding is null && spoof is { IsLikelySpoof: true })
            {
                ForwardingReason = detectedForwarding,
                SpoofReason = detectedForwarding is null && spoof is { IsLikelySpoof: true } or { IsNoise: true } ? spoof.Reason : null,
                IsSpoofingNoise = detectedForwarding is null && spoof is { IsNoise: true },
            };
    }

    /// <summary>A label for a stored key, for the audit log and alerts.</summary>
    public static string LabelFor(string key) =>
        key.StartsWith(IpPrefix, StringComparison.Ordinal) ? key[IpPrefix.Length..] : KnownSenders.Find(key)?.Name ?? key;
}
