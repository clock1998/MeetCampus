using MeetCampus.Configuration;
using MeetCampus.Data;
using MeetCampus.Data.User;
using MeetCampus.Features.Recommendations.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MeetCampus.Features.Recommendations.Services;

public sealed class RecommendationBatchWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<MatchingOptions> matchingOptions,
    TimeProvider timeProvider,
    ILogger<RecommendationBatchWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            var batchDate = DateOnly.FromDateTime(now.UtcDateTime);
            try
            {
                await ProcessPendingViewersAsync(batchDate, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recommendation batch worker could not complete its viewer scan.");
            }

            var retryDelay = TimeSpan.FromMinutes(matchingOptions.Value.WorkerRetryIntervalMinutes);
            var nextRunCalculationTime = timeProvider.GetUtcNow();
            var nextUtcDay = new DateTimeOffset(nextRunCalculationTime.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
            var delay = Min(retryDelay, nextUtcDay - nextRunCalculationTime);
            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ProcessPendingViewersAsync(DateOnly batchDate, CancellationToken cancellationToken)
    {
        // TODO: Page eligible viewers to bound memory use as the member base grows.
        ApplicationUser[] viewers;
        await using (var scanScope = scopeFactory.CreateAsyncScope())
        {
            var dbContext = scanScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            viewers = await dbContext.AccountLifecycles.AsNoTracking()
                .Where(lifecycle => lifecycle.Status == AccountStatus.Active && lifecycle.DiscoverabilityOptIn
                    && !dbContext.RecommendationBatches.Any(batch =>
                        batch.ViewerUserId == lifecycle.ApplicationUserId && batch.BatchDate == batchDate))
                .OrderBy(lifecycle => lifecycle.ApplicationUserId)
                .Select(lifecycle => lifecycle.ApplicationUser)
                .ToArrayAsync(cancellationToken);
        }

        var created = 0;
        var alreadyExists = 0;
        var ineligible = 0;
        var failures = 0;
        foreach (var viewer in viewers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var processingScope = scopeFactory.CreateAsyncScope();
                var batchService = processingScope.ServiceProvider.GetRequiredService<RecommendationBatchService>();
                var result = await batchService.CreateDailyBatchAsync(viewer, cancellationToken);
                switch (result)
                {
                    case BatchCreationStatus.Created:
                        created++;
                        break;
                    case BatchCreationStatus.AlreadyExists:
                        alreadyExists++;
                        break;
                    case BatchCreationStatus.ViewerIneligible:
                        ineligible++;
                        break;
                    default:
                        throw new InvalidOperationException("Unknown recommendation batch creation result.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures++;
                logger.LogError(exception, "Failed to create a recommendation batch for a viewer.");
            }
        }

        logger.LogInformation(
            "Recommendation batch pass completed. Pending viewers: {PendingCount}; created: {CreatedCount}; already existed: {AlreadyExistsCount}; ineligible: {IneligibleCount}; failures: {FailureCount}.",
            viewers.Length,
            created,
            alreadyExists,
            ineligible,
            failures);
    }

    private static TimeSpan Min(TimeSpan first, TimeSpan second) => first <= second ? first : second;
}
