using DotMarc.Audit;
using DotMarc.Data;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Senders;

/// <summary>Reads and records decisions about a domain's senders (see SenderApproval), audited like other domain
/// edits.</summary>
public static class SenderApprovalService
{
    public static async Task<Dictionary<string, SenderApproval>> GetAsync(DotMarcDbContext context, int domainId, CancellationToken cancellationToken = default) =>
        await context.SenderApprovals
            .AsNoTracking()
            .Where(approval => approval.DomainId == domainId)
            .ToDictionaryAsync(approval => approval.SenderKey, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Records a decision about one sender, or clears it with a null status so the sender is unreviewed
    /// again.</summary>
    public static async Task SetAsync(DotMarcDbContext context, AuditActor actor, int domainId, string senderKey, SenderApprovalStatus? status, CancellationToken cancellationToken = default)
    {
        var domain = await context.Domains.SingleAsync(d => d.Id == domainId, cancellationToken).ConfigureAwait(false);
        var existing = await context.SenderApprovals
            .SingleOrDefaultAsync(approval => approval.DomainId == domainId && approval.SenderKey == senderKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing?.Status == status)
        {
            return;
        }

        var changes = new AuditChanges().Field("Status", Describe(existing?.Status), Describe(status));
        if (status is { } newStatus)
        {
            if (existing is null)
            {
                existing = new SenderApproval { DomainId = domainId, SenderKey = senderKey };
                context.SenderApprovals.Add(existing);
            }

            existing.Status = newStatus;
            existing.DecidedBy = actor.Email ?? actor.Name;
            existing.DecidedUtc = DateTimeOffset.UtcNow;
            existing.IsAutomatic = false;
            existing.Reason = null;
        }
        else if (existing is not null)
        {
            context.SenderApprovals.Remove(existing);
        }

        var label = SenderIdentity.LabelFor(senderKey);
        AuditLog.Record(context, actor, AuditActions.DomainSenderReviewed, AuditTarget.For(domain),
            $"Marked {label} as {Describe(status).ToLowerInvariant()} for {domain.Name}", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The name the automatic sender review records its decisions under, in the decision and the audit log.</summary>
    public const string AutomaticReviewer = "Automatic sender review";

    /// <summary>Records the automatic review's decision about a sender nobody has decided on. Returns false, and changes
    /// nothing, when the sender already has a decision: a person's decision is never replaced, and neither is an
    /// earlier automatic one.</summary>
    public static async Task<bool> SetAutomaticAsync(DotMarcDbContext context, Domain domain, string senderKey, SenderApprovalStatus status, string reason,
        CancellationToken cancellationToken = default)
    {
        if (await context.SenderApprovals.AnyAsync(approval => approval.DomainId == domain.Id && approval.SenderKey == senderKey, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var limitedReason = reason.Length <= 1000 ? reason : reason[..999] + "…";
        context.SenderApprovals.Add(new SenderApproval
        {
            DomainId = domain.Id,
            SenderKey = senderKey,
            Status = status,
            DecidedBy = AutomaticReviewer,
            DecidedUtc = DateTimeOffset.UtcNow,
            IsAutomatic = true,
            Reason = limitedReason,
        });
        var label = SenderIdentity.LabelFor(senderKey);
        AuditLog.Record(context, AuditActor.ForSystem(AutomaticReviewer), AuditActions.DomainSenderReviewed, AuditTarget.For(domain),
            $"Automatically marked {label} as {Describe(status).ToLowerInvariant()} for {domain.Name}: {limitedReason}",
            new AuditChanges().Field("Status", Describe(null), Describe(status)));
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public static string Describe(SenderApprovalStatus? status) => status switch
    {
        SenderApprovalStatus.Approved => "Approved",
        SenderApprovalStatus.NotOurs => "Not ours",
        SenderApprovalStatus.Forwarder => "Forwarder",
        _ => "Unreviewed",
    };
}
