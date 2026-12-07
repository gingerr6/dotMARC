using DotMarc.Data;
using DotMarc.IpEnrichment;
using DotMarc.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DotMarc.Senders;

/// <summary>Goes through every monitored domain's Unreviewed senders and decides what it safely can: Approved for a
/// recognised service set up for the domain, Forwarder for the domain's own mail passed on by someone else. Anything
/// it isn't sure of, and anything that may be spoofing, is left Unreviewed for a person. It never marks a sender Not
/// ours and never replaces a decision that already exists. In practice mode it saves nothing and only records what it
/// would have done. Every run, and what it did about each sender, is kept for the Automatic sender review page.</summary>
public sealed class SenderAutoReviewer(
    IDbContextFactory<DotMarcDbContext> dbFactory,
    ILogger<SenderAutoReviewer> logger,
    IReverseDnsLookup? reverseDnsLookup = null)
{
    /// <summary>Held for the length of a run, so two instances (or a scheduled run and Run now) never run at once.</summary>
    internal const long LeaderLockKey = 84_200_031;

    /// <summary>Fresh reverse-DNS lookups per run, for senders whose name isn't known yet. Names already looked up come
    /// from the cache; the rest are picked up on a later run.</summary>
    internal const int MaxReverseDnsLookupsPerRun = 200;

    /// <summary>Runs kept for the review page. Older ones are removed at the end of each run.</summary>
    internal const int RunsKept = 60;

    public const string ScheduleStarter = "Schedule";

    /// <summary>Runs the review now. Returns the run, or null when another run is already going.</summary>
    public async Task<SenderReviewRun?> RunAsync(string startedBy, CancellationToken cancellationToken = default)
    {
        await using var lockContext = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var connectionString = lockContext.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");
        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", lockConnection))
        {
            lockCommand.Parameters.AddWithValue("key", LeaderLockKey);
            if (!(bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
            {
                logger.LogInformation("An automatic sender review is already running; not starting another.");
                return null;
            }
        }

        try
        {
            return await RunLockedAsync(startedBy, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", lockConnection);
            unlock.Parameters.AddWithValue("key", LeaderLockKey);
            await unlock.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<SenderReviewRun> RunLockedAsync(string startedBy, CancellationToken cancellationToken)
    {
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var settings = await SourceSuggestionSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
        var run = new SenderReviewRun { StartedUtc = DateTimeOffset.UtcNow, StartedBy = startedBy, PracticeMode = settings.AutoReviewPracticeMode };
        context.SenderReviewRuns.Add(run);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var ranges = await IpInfoService.GetCachedRangesAsync(context, cancellationToken).ConfigureAwait(false);
            var domainIds = await context.Domains.AsNoTracking().Where(domain => domain.IsMonitored).OrderBy(domain => domain.Name)
                .Select(domain => domain.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var lookupsLeft = MaxReverseDnsLookupsPerRun;
            foreach (var domainId in domainIds)
            {
                lookupsLeft = await ReviewDomainAsync(run, domainId, ranges, lookupsLeft, cancellationToken).ConfigureAwait(false);
                run.DomainsChecked++;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The automatic sender review stopped early.");
            run.Error = "The review stopped early: " + exception.Message;
            if (run.Error.Length > 1000)
            {
                run.Error = run.Error[..999] + "…";
            }
        }

        run.Approved = run.Items.Count(item => item.Outcome == SenderReviewOutcome.Approved);
        run.Forwarders = run.Items.Count(item => item.Outcome == SenderReviewOutcome.Forwarder);
        run.LeftForReview = run.Items.Count(item => item.Outcome == SenderReviewOutcome.LeftForReview);
        run.FinishedUtc = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        var stale = await context.SenderReviewRuns.OrderByDescending(old => old.StartedUtc).Skip(RunsKept).ToListAsync(CancellationToken.None).ConfigureAwait(false);
        if (stale.Count > 0)
        {
            context.SenderReviewRuns.RemoveRange(stale);
            await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }

        logger.LogInformation("Automatic sender review {Mode}: {Approved} approved, {Forwarders} forwarders, {Left} left for a person across {Domains} domains.",
            run.PracticeMode ? "(practice)" : "", run.Approved, run.Forwarders, run.LeftForReview, run.DomainsChecked);
        return run;
    }

    private async Task<int> ReviewDomainAsync(SenderReviewRun run, int domainId, IReadOnlyList<IpRange> ranges, int lookupsLeft, CancellationToken cancellationToken)
    {
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var cutoff = DomainStatistics.GetWindowCutoffUtc();
        var domain = await context.Domains.AsNoTracking().AsSplitQuery()
            .Include(d => d.Reports.Where(report => report.ReceivedUtc >= cutoff)).ThenInclude(report => report.Records).ThenInclude(record => record.AuthDetails)
            .Include(d => d.Reports.Where(report => report.ReceivedUtc >= cutoff)).ThenInclude(report => report.Records).ThenInclude(record => record.OverrideReasons)
            .SingleAsync(d => d.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (domain.Reports.Count == 0)
        {
            return lookupsLeft;
        }

        var ips = domain.Reports.SelectMany(report => report.Records).Select(record => record.SourceIp).Distinct().ToList();
        var hostNames = await IpHostNameService.GetCachedAsync(context, ips, cancellationToken).ConfigureAwait(false);
        foreach (var ip in ips)
        {
            hostNames.TryGetValue(ip, out var cached);
            if (cached is null && reverseDnsLookup is not null && lookupsLeft > 0)
            {
                lookupsLeft--;
                hostNames[ip] = await IpHostNameService.EnrichAsync(dbFactory, reverseDnsLookup, ip, cancellationToken).ConfigureAwait(false);
            }
        }

        var owners = await IpInfoService.GetCachedAsync(context, ips, cancellationToken).ConfigureAwait(false);
        var decisions = await SenderApprovalService.GetAsync(context, domain.Id, cancellationToken).ConfigureAwait(false);
        foreach (var candidate in SenderCandidateBuilder.Build(domain, domain.Reports, hostNames, owners, ranges))
        {
            if (decisions.ContainsKey(candidate.Identity.Key) || !SourceReview.CountsAsUnreviewed(candidate.Identity, null))
            {
                continue;
            }

            var decision = SenderReviewRules.Decide(candidate, domain.Name);
            var outcome = decision.Outcome ?? SenderReviewOutcome.LeftForReview;
            if (!run.PracticeMode && decision.Outcome is { } decided)
            {
                var status = decided == SenderReviewOutcome.Forwarder ? SenderApprovalStatus.Forwarder : SenderApprovalStatus.Approved;
                // Someone may have decided while the run was going; their decision stands and this one is dropped.
                if (!await SenderApprovalService.SetAutomaticAsync(context, domain, candidate.Identity.Key, status, decision.Reason, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
            }

            run.Items.Add(new SenderReviewItem
            {
                DomainId = domain.Id,
                DomainName = domain.Name,
                SenderKey = candidate.Identity.Key,
                SenderLabel = candidate.Identity.Label,
                Volume = candidate.Volume,
                Outcome = outcome,
                DecidedBy = "Rules",
                Reason = decision.Reason.Length <= 1000 ? decision.Reason : decision.Reason[..999] + "…",
            });
        }

        return lookupsLeft;
    }
}
