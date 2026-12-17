using DotMarc.Data;
using DotMarc.Demo;
using DotMarc.IpEnrichment;
using DotMarc.MtaSts;
using DotMarc.Notifications;
using DotMarc.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DotMarc.Senders;

/// <summary>Goes through every monitored domain's Unreviewed senders and decides what it safely can: Approved for a
/// recognised service set up for the domain, Forwarder for the domain's own mail passed on by someone else. The rules
/// go first (see SenderReviewRules); what they leave goes to the AI step, when a provider is connected, which decides
/// only on a high-confidence answer (see SenderReviewAi.Decide). Anything it isn't sure of, and anything that may be
/// spoofing, is left Unreviewed for a person, and a live run raises the Senders need review alert for its domain. It never marks a sender Not
/// ours and never replaces a decision that already exists. In practice mode it saves nothing and only records what it
/// would have done. Every run, and what it did about each sender, is kept for the Automatic sender review page.</summary>
public sealed class SenderAutoReviewer(
    IDbContextFactory<DotMarcDbContext> dbFactory,
    ILogger<SenderAutoReviewer> logger,
    IReverseDnsLookup? reverseDnsLookup = null,
    ISenderReviewClient? reviewClient = null,
    ISecretStore? secretStore = null,
    IAlertingService? alerting = null,
    IOptions<DemoOptions>? demoOptions = null,
    IMxHostsLookup? mxHostsLookup = null)
{
    /// <summary>How long the AI's answer about a sender is reused instead of asking again.</summary>
    internal static readonly TimeSpan AiAnswerKeptFor = TimeSpan.FromDays(7);

    /// <summary>Held for the length of a run, so two instances (or a scheduled run and Run now) never run at once.</summary>
    internal const long LeaderLockKey = 84_200_031;

    /// <summary>Fresh reverse-DNS lookups per run, for senders whose name isn't known yet. Names already looked up come
    /// from the cache; the rest are picked up on a later run.</summary>
    internal const int MaxReverseDnsLookupsPerRun = 200;

    /// <summary>Fresh MX lookups per run, for envelope domains that might be a recipient's filter. Remembered answers
    /// don't count; domains past the cap are picked up on a later run.</summary>
    internal const int MaxMxLookupsPerRun = 40;

    private int _mxLookupsLeft;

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
            var ai = await AiAccessAsync(context, settings, cancellationToken).ConfigureAwait(false);
            var domainIds = await context.Domains.AsNoTracking().Where(domain => domain.IsMonitored).OrderBy(domain => domain.Name)
                .Select(domain => domain.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var lookupsLeft = MaxReverseDnsLookupsPerRun;
            _mxLookupsLeft = MaxMxLookupsPerRun;
            foreach (var domainId in domainIds)
            {
                lookupsLeft = await ReviewDomainAsync(run, domainId, ranges, lookupsLeft, ai, cancellationToken).ConfigureAwait(false);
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
        run.SpoofingNoise = run.Items.Count(item => item.Outcome == SenderReviewOutcome.SpoofingNoise);
        run.FinishedUtc = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        var stale = await context.SenderReviewRuns.OrderByDescending(old => old.StartedUtc).Skip(RunsKept).ToListAsync(CancellationToken.None).ConfigureAwait(false);
        if (stale.Count > 0)
        {
            context.SenderReviewRuns.RemoveRange(stale);
            await context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (!run.PracticeMode && run.Error is null)
        {
            await FlagDomainsAsync(run, CancellationToken.None).ConfigureAwait(false);
        }

        logger.LogInformation("Automatic sender review {Mode}: {Approved} approved, {Forwarders} forwarders, {Left} left for a person across {Domains} domains.",
            run.PracticeMode ? "(practice)" : "", run.Approved, run.Forwarders, run.LeftForReview, run.DomainsChecked);
        return run;
    }

    private async Task<int> ReviewDomainAsync(SenderReviewRun run, int domainId, IReadOnlyList<IpRange> ranges, int lookupsLeft, AiAccess? ai,
        CancellationToken cancellationToken)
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
        var envelopeMx = await LookupEnvelopeMxAsync(domain, hostNames, cancellationToken).ConfigureAwait(false);
        var decisions = await SenderApprovalService.GetAsync(context, domain.Id, cancellationToken).ConfigureAwait(false);
        foreach (var candidate in SenderCandidateBuilder.Build(domain, domain.Reports, hostNames, owners, ranges, envelopeMx))
        {
            if (decisions.ContainsKey(candidate.Identity.Key))
            {
                continue;
            }

            if (candidate.Identity.IsSpoofingNoise)
            {
                run.Items.Add(Item(domain, candidate, SenderReviewOutcome.SpoofingNoise, "Rules", candidate.Identity.SpoofReason ?? "Small and failing both checks.", null));
                continue;
            }

            if (!SourceReview.CountsAsUnreviewed(candidate.Identity, null))
            {
                continue;
            }

            var decision = SenderReviewRules.Decide(candidate, domain.Name);
            var decidedBy = "Rules";
            SenderReviewAiResult? answer = null;
            if (decision.Outcome is null && ai is not null)
            {
                (answer, var reused) = await AskAiAsync(context, ai, domain, candidate, cancellationToken).ConfigureAwait(false);
                if (answer is not null)
                {
                    decision = SenderReviewAi.Decide(candidate, answer);
                    decidedBy = "AI";
                    if (reused is { } askedUtc)
                    {
                        decision = decision with { Reason = $"{decision.Reason} (asked on {UkTime.Date(askedUtc)})" };
                    }
                }
                else
                {
                    decision = decision with { Reason = $"{decision.Reason} The AI wasn't asked: this run's limit of {ai.Limit} questions was reached, so the next run will ask." };
                }
            }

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

            run.Items.Add(Item(domain, candidate, outcome, decidedBy, decision.Reason, answer));
        }

        return lookupsLeft;
    }

    /// <summary>MX hosts for envelope domains that already have the domain's own DKIM and a non-aligned SPF result,
    /// so a recipient's filter can be recognised. Nothing is looked up when that evidence isn't there.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> LookupEnvelopeMxAsync(Domain domain,
        IReadOnlyDictionary<string, IpHostName> hostNames, CancellationToken cancellationToken)
    {
        if (mxHostsLookup is null)
        {
            return null;
        }

        var recordsByIp = domain.Reports.SelectMany(report => report.Records).ToLookup(record => record.SourceIp);
        var domains = recordsByIp.SelectMany(group =>
        {
            hostNames.TryGetValue(group.Key, out var cached);
            return ForwardingDetector.EnvelopeDomainsToCheck(group.Select(ForwardingEvidence.From), cached?.HostName);
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (domains.Count == 0)
        {
            return null;
        }

        var (hosts, lookupsMade) = await ForwardingMxLookup.LookupAsync(mxHostsLookup, domains, cancellationToken, _mxLookupsLeft).ConfigureAwait(false);
        _mxLookupsLeft -= lookupsMade;
        return hosts;
    }

    private static SenderReviewItem Item(Domain domain, SenderCandidate candidate, SenderReviewOutcome outcome, string decidedBy, string reason,
        SenderReviewAiResult? answer) => new()
    {
        DomainId = domain.Id,
        DomainName = domain.Name,
        SenderKey = candidate.Identity.Key,
        SenderLabel = candidate.Identity.Label,
        Volume = candidate.Volume,
        DmarcPassVolume = candidate.DmarcPassVolume,
        Outcome = outcome,
        DecidedBy = decidedBy,
        Reason = reason.Length <= 1000 ? reason : reason[..999] + "…",
        AiVerdict = answer?.Verdict,
        AiConfidence = answer?.Confidence,
        AiReason = answer?.Reason,
    };

    /// <summary>Everything the AI step needs for a run, or null when it can't run: no provider connected, no key, no
    /// client, a limit of 0, or the demo (which never sends data to a provider).</summary>
    private sealed record AiAccess(string Endpoint, string Model, string ApiKey, ISenderReviewClient Client, int Limit)
    {
        public int CallsLeft { get; set; } = Limit;
    }

    private async Task<AiAccess?> AiAccessAsync(DotMarcDbContext context, SourceSuggestionSettings settings, CancellationToken cancellationToken)
    {
        if (reviewClient is null || secretStore is null || demoOptions?.Value.Enabled == true || !settings.IsReady() || settings.AutoReviewMaxAiQuestions <= 0)
        {
            return null;
        }

        var apiKey = await secretStore.GetSecretAsync(SourceSuggestionSettings.ApiKeySecretKey, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(apiKey) ? null : new AiAccess(settings.Endpoint!, settings.Model!, apiKey, reviewClient, settings.AutoReviewMaxAiQuestions);
    }

    /// <summary>The AI's answer about a sender: reused from a run in the last week when there is one (with when it was
    /// asked), otherwise asked now. Null when today's limit is used up.</summary>
    private static async Task<(SenderReviewAiResult? Answer, DateTimeOffset? Reused)> AskAiAsync(DotMarcDbContext context, AiAccess ai, Domain domain,
        SenderCandidate candidate, CancellationToken cancellationToken)
    {
        var since = DateTimeOffset.UtcNow - AiAnswerKeptFor;
        var earlier = await context.SenderReviewItems.AsNoTracking()
            .Where(item => item.DomainId == domain.Id && item.SenderKey == candidate.Identity.Key && item.AiVerdict != null)
            .Join(context.SenderReviewRuns, item => item.SenderReviewRunId, run => run.Id, (item, run) => new { item.AiVerdict, item.AiConfidence, item.AiReason, run.StartedUtc })
            .Where(asked => asked.StartedUtc >= since)
            .OrderByDescending(asked => asked.StartedUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (earlier is not null)
        {
            return (new SenderReviewAiResult(earlier.AiVerdict, earlier.AiConfidence, earlier.AiReason, null), earlier.StartedUtc);
        }

        if (ai.CallsLeft <= 0)
        {
            return (null, null);
        }

        ai.CallsLeft--;
        var answer = await ai.Client.ReviewSenderAsync(ai.Endpoint, ai.Model, ai.ApiKey, SenderReviewFacts.From(candidate, domain.Name), cancellationToken).ConfigureAwait(false);
        return (answer, null);
    }

    /// <summary>After a live run: a Senders need review alert for each domain with senders left for a person, and the
    /// alert closed for each domain checked that has none left.</summary>
    private async Task FlagDomainsAsync(SenderReviewRun run, CancellationToken cancellationToken)
    {
        if (alerting is null)
        {
            return;
        }

        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var monitored = await context.Domains.AsNoTracking().Where(domain => domain.IsMonitored).Select(domain => domain.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        var left = run.Items.Where(item => item.Outcome == SenderReviewOutcome.LeftForReview).ToLookup(item => item.DomainName);
        foreach (var domainName in monitored)
        {
            try
            {
                var waiting = left[domainName].OrderByDescending(item => item.Volume).ToList();
                if (waiting.Count == 0)
                {
                    await alerting.ResolveSendersNeedReviewAsync(domainName, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var named = string.Join(", ", waiting.Take(5).Select(item => $"{item.SenderLabel} ({item.Volume:N0} message{(item.Volume == 1 ? "" : "s")})"));
                var more = waiting.Count > 5 ? $" and {waiting.Count - 5} more" : "";
                await alerting.RaiseSendersNeedReviewAsync(domainName,
                    $"The automatic sender review left {waiting.Count} sender(s) on '{domainName}' for a person: {named}{more}. " +
                    "Approve, mark as a forwarder or mark not ours on the domain's Sources tab; Manage > Sender review says why each was left.",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Couldn't update the Senders need review alert for {Domain}.", domainName);
            }
        }
    }
}
