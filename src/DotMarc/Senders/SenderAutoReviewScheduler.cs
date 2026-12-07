using DotMarc.Data;
using DotMarc.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotMarc.Senders;

/// <summary>Starts the automatic sender review once a day, after the overnight reports are in. It checks every 15
/// minutes and runs when the review is switched on, it's past <see cref="RunAfterUkTime"/>, and there's no scheduled
/// run yet for today's UK date. Runs are recorded in the database, so a restart doesn't run it twice in a day.</summary>
public sealed class SenderAutoReviewScheduler(IDbContextFactory<DotMarcDbContext> dbFactory, SenderAutoReviewer reviewer, TimeProvider timeProvider,
    ILogger<SenderAutoReviewScheduler> logger) : BackgroundService
{
    public static readonly TimeOnly RunAfterUkTime = new(3, 0);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(2), timeProvider, stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                if (await IsDueAsync(timeProvider.GetUtcNow(), stoppingToken).ConfigureAwait(false))
                {
                    await reviewer.RunAsync(SenderAutoReviewer.ScheduleStarter, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Checking whether the automatic sender review is due failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task<bool> IsDueAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var settings = await SourceSuggestionSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
        if (!settings.AutoReviewEnabled)
        {
            return false;
        }

        var lastScheduled = await context.SenderReviewRuns.AsNoTracking()
            .Where(run => run.StartedBy == SenderAutoReviewer.ScheduleStarter)
            .OrderByDescending(run => run.StartedUtc)
            .Select(run => (DateTimeOffset?)run.StartedUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return IsDue(nowUtc, lastScheduled);
    }

    /// <summary>Due when it's past the run time in the UK today and the last scheduled run was on an earlier UK date.</summary>
    public static bool IsDue(DateTimeOffset nowUtc, DateTimeOffset? lastScheduledUtc)
    {
        var nowUk = UkTime.ToUk(nowUtc);
        if (TimeOnly.FromDateTime(nowUk.DateTime) < RunAfterUkTime)
        {
            return false;
        }

        return lastScheduledUtc is not { } last || DateOnly.FromDateTime(UkTime.ToUk(last).DateTime) < DateOnly.FromDateTime(nowUk.DateTime);
    }
}
