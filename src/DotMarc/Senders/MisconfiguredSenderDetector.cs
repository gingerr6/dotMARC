using DotMarc.Data;
using DotMarc.Reporting;

namespace DotMarc.Senders;

/// <summary>One SPF check from a report record's auth_results: the domain, the result, and the scope (mfrom is the
/// envelope sender, helo is the server's own name).</summary>
public sealed record SpfAuthResult(string Domain, DmarcMechanismResult Result, string? Scope);

/// <summary>One report record, cut down to what <see cref="MisconfiguredSenderDetector"/> reads. SpfResult and
/// DkimResult are the aligned (policy) results. SpfChecks and DkimSignatures are the raw auth_results.</summary>
public sealed record MisconfiguredEvidence(int MessageCount, string HeaderFrom, AuthResult SpfResult, AuthResult DkimResult,
    IReadOnlyList<SpfAuthResult> SpfChecks, IReadOnlyList<(string Domain, DmarcMechanismResult Result)> DkimSignatures)
{
    public static MisconfiguredEvidence From(ReportRecord record) => new(record.MessageCount, record.HeaderFrom, record.SpfResult, record.DkimResult,
        record.AuthDetails.Where(detail => detail.Mechanism == DmarcAuthMechanism.Spf).Select(detail => new SpfAuthResult(detail.Domain, detail.Result, detail.Scope)).ToList(),
        record.AuthDetails.Where(detail => detail.Mechanism == DmarcAuthMechanism.Dkim).Select(detail => (detail.Domain, detail.Result)).ToList());
}

/// <summary>Tells a service the domain really uses, which hasn't been set up for DMARC, from a forwarder and from an
/// impostor. A forwarder keeps the domain's own DKIM signature (passing, or broken because the message was changed on
/// the way). An impostor has no such signature either, and can pass SPF for a domain they control, so a passing SPF
/// result for some other domain is not enough on its own. This only flags mail where at least half the source's
/// messages failed DMARC (neither aligned SPF nor aligned DKIM passed) and, on those messages, there is no DKIM
/// signature of the header-From domain at all (none, or only signatures of other domains), while auth_results SPF
/// passed for an envelope domain that is not aligned with the header-From. That envelope has to be a platform: its
/// name belongs to a service in <see cref="KnownSenders"/>, or it shares a registrable domain with the source's
/// reverse-DNS name and that name is itself a known service. A helo pass is the server's name, not the envelope, so
/// it doesn't count. The reason names the platform so a person can set it up to sign as the domain instead of
/// approving the IP.</summary>
public static class MisconfiguredSenderDetector
{
    /// <summary>Why a source looks like the domain's own sender that isn't set up for DMARC, or null when it doesn't.
    /// totalVolume is all the source's messages. sourceHostName is the source IP's reverse-DNS name, when it is known.
    /// records may be only the ones that failed DMARC.</summary>
    public static string? Detect(int totalVolume, string? sourceHostName, IEnumerable<MisconfiguredEvidence> records)
    {
        if (totalVolume <= 0)
        {
            return null;
        }

        var host = ForwardingDetector.NormalizeHost(sourceHostName);
        int matching = 0;
        string? platform = null, envelope = null, headerFrom = null;
        var best = 0;
        foreach (var record in records)
        {
            var from = ForwardingDetector.NormalizeHost(record.HeaderFrom);
            if (from.Length == 0 || !FailedDmarc(record) || HasOwnSignature(record) || CredibleEnvelope(record, host) is not { } found)
            {
                continue;
            }

            matching += record.MessageCount;
            if (record.MessageCount > best)
            {
                best = record.MessageCount;
                platform = found.Platform;
                envelope = found.Envelope;
                headerFrom = from;
            }
        }

        // At least half the source's mail, the same bar ForwardingDetector uses. A few failures beside mail that
        // passed aren't this.
        if (platform is null || envelope is null || headerFrom is null || matching * 2 < totalVolume)
        {
            return null;
        }

        return $"Looks like the domain's own sender that isn't set up for DMARC: {platform} passed SPF for its own envelope domain ({envelope}) but the mail wasn't signed with the domain's DKIM. Set the service up to sign as {headerFrom} (or send through the domain's own mail system) rather than approving it.";
    }

    private static bool FailedDmarc(MisconfiguredEvidence record) =>
        record.SpfResult != AuthResult.Pass && record.DkimResult != AuthResult.Pass;

    /// <summary>A DKIM signature of the header-From domain, whatever its result, other than "none" (no signature).
    /// A fail still means the domain's signature was on the message, which is forwarding, not a missing setup.</summary>
    private static bool HasOwnSignature(MisconfiguredEvidence record) =>
        record.DkimSignatures.Any(signature => signature.Result != DmarcMechanismResult.None
            && DomainStatistics.AlignsWithHeaderFrom(signature.Domain, record.HeaderFrom));

    private readonly record struct PlatformEnvelope(string Envelope, string Platform);

    /// <summary>A passing SPF result for the envelope (mfrom, or a check with no scope) whose domain is not the
    /// header-From domain, and which is a known platform or shares its registrable domain with a known service's
    /// reverse-DNS name. A recognised platform wins over one that only lines up with the server's name.</summary>
    private static PlatformEnvelope? CredibleEnvelope(MisconfiguredEvidence record, string sourceHost)
    {
        var passes = record.SpfChecks.Where(check => check.Result == DmarcMechanismResult.Pass && !IsHelo(check.Scope)).ToList();
        var explicitMfrom = passes.Where(check => !string.IsNullOrWhiteSpace(check.Scope)).ToList();
        if (explicitMfrom.Count > 0)
        {
            passes = explicitMfrom;
        }

        PlatformEnvelope? alignedWithServer = null;
        foreach (var check in passes)
        {
            if (DomainStatistics.AlignsWithHeaderFrom(check.Domain, record.HeaderFrom))
            {
                continue;
            }

            if (KnownSenders.Recognise(check.Domain, organization: null) is { } platform)
            {
                return new PlatformEnvelope(ForwardingDetector.NormalizeHost(check.Domain), platform.Name);
            }

            if (alignedWithServer is null && sourceHost.Length > 0
                && ForwardingDetector.SharesRegistrableDomain(check.Domain, sourceHost)
                && KnownSenders.Recognise(sourceHost, organization: null) is { } service)
            {
                alignedWithServer = new PlatformEnvelope(ForwardingDetector.NormalizeHost(check.Domain), service.Name);
            }
        }

        return alignedWithServer;
    }

    private static bool IsHelo(string? scope) => string.Equals(scope?.Trim(), "helo", StringComparison.OrdinalIgnoreCase);
}
