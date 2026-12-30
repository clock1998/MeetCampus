using System.Security.Cryptography;
using MeetCampus.Configuration;
using MeetCampus.Data;
using MeetCampus.Data.Matching;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Models;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Recommendations.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MeetCampus.Features.Recommendations.Services;

public sealed class RecommendationBatchService(
    ApplicationDbContext dbContext,
    CandidateScreeningService screeningService,
    AccountEligibilityService accountEligibilityService,
    MatchEligibilityService matchEligibilityService,
    ScoringInputService scoringInputService,
    IOptions<MatchingOptions> matchingOptions,
    TimeProvider timeProvider)
{
    public async Task<BatchCreationStatus> CreateDailyBatchAsync(ApplicationUser viewer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        if (viewer.Id == Guid.Empty)
            throw new ArgumentException("A viewer ID is required.", nameof(viewer));

        var viewerId = viewer.Id;
        var screening = await screeningService.ScreenAsync(viewer, cancellationToken);
        if (!screening.ViewerIsEligible)
            return BatchCreationStatus.ViewerIneligible;

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await LockViewerAsync(viewerId, cancellationToken);

        var now = timeProvider.GetUtcNow();
        var batchDate = DateOnly.FromDateTime(now.UtcDateTime);
        if (await BatchExistsAsync(viewerId, batchDate, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return BatchCreationStatus.AlreadyExists;
        }

        if (!await IsViewerEligibleAsync(viewerId, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return BatchCreationStatus.ViewerIneligible;
        }

        var capacity = await GetAvailableCapacityAsync(viewerId, cancellationToken);
        var batch = new RecommendationBatch
        {
            Id = Guid.NewGuid(),
            ViewerUserId = viewerId,
            BatchDate = batchDate,
            CreatedAt = now
        };

        await AddEligibleCandidatesAsync(batch, screening.Candidates, capacity, cancellationToken);

        // TODO: Coordinate eligibility-changing writes with batch creation to prevent changes between this check and commit.
        if (!await IsViewerEligibleAsync(viewerId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return BatchCreationStatus.ViewerIneligible;
        }

        dbContext.RecommendationBatches.Add(batch);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return BatchCreationStatus.Created;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_RecommendationBatches_ViewerUserId_BatchDate" })
        {
            await transaction.RollbackAsync(cancellationToken);
            DetachBatch(batch);
            return BatchCreationStatus.AlreadyExists;
        }
    }

    private async Task<bool> IsViewerEligibleAsync(Guid viewerId, CancellationToken cancellationToken)
    {
        var viewer = await dbContext.Users.AsNoTracking()
            .SingleOrDefaultAsync(user => user.Id == viewerId, cancellationToken);
        return viewer is not null
            && (await accountEligibilityService.GetEligibilityAsync(viewer, cancellationToken)).IsEligibleForRecommendationGeneration;
    }

    // Serialize cooperating batch operations per viewer until the transaction commits or rolls back.
    private async Task LockViewerAsync(Guid viewerId, CancellationToken cancellationToken)
    {
        var lockKey = $"MeetCampus:recommendations:{viewerId:D}";
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
    }

    private Task<bool> BatchExistsAsync(Guid viewerId, DateOnly batchDate, CancellationToken cancellationToken) =>
        dbContext.RecommendationBatches.AsNoTracking()
            .AnyAsync(batch => batch.ViewerUserId == viewerId && batch.BatchDate == batchDate, cancellationToken);

    private async Task<int> GetAvailableCapacityAsync(Guid viewerId, CancellationToken cancellationToken)
    {
        var unseenCount = await dbContext.RecommendationItems.AsNoTracking()
            .Where(item => item.RecommendationBatch.ViewerUserId == viewerId && item.Decision == RecommendationDecision.Unseen)
            .CountAsync(cancellationToken);
        return Math.Min(matchingOptions.Value.NewRecommendationsPerUserPerDay,
            Math.Max(0, matchingOptions.Value.MaxUnseenRecommendations - unseenCount));
    }

    private async Task AddEligibleCandidatesAsync(
        RecommendationBatch batch, IReadOnlyList<ScreenedCandidate> candidates, int capacity, CancellationToken cancellationToken)
    {
        var incomingIds = await dbContext.ContactRequests.AsNoTracking()
            .ActiveIncoming(batch.ViewerUserId, timeProvider.GetUtcNow())
            .Select(request => request.SenderUserId)
            .ToListAsync(cancellationToken);
        var incoming = incomingIds.ToHashSet();
        var orderedCandidates = candidates.OrderByDescending(candidate => incoming.Contains(candidate.CandidateUserId))
            .ThenByDescending(candidate => candidate.Score.Score)
            .ThenBy(candidate => candidate.CandidateUserId);

        foreach (var candidate in orderedCandidates)
        {
            if (batch.Items.Count >= capacity)
                break;
            if (await HasExcludedRecommendationAsync(batch.ViewerUserId, candidate.CandidateUserId, cancellationToken)
                || !await IsPairEligibleAsync(batch.ViewerUserId, candidate.CandidateUserId, cancellationToken))
                continue;

            var input = await scoringInputService.LoadAsync(batch.ViewerUserId, candidate.CandidateUserId, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(candidate.InputFingerprint, ScoringInputFingerprint.Create(input)))
                continue;

            batch.Items.Add(CreateItem(candidate, batch.Items.Count));
        }
    }

    private async Task<bool> IsPairEligibleAsync(Guid viewerId, Guid candidateId, CancellationToken cancellationToken) =>
        !await HasContactHistoryAsync(viewerId, candidateId, cancellationToken)
        && await matchEligibilityService.GetStatusAsync(viewerId, candidateId, cancellationToken) == MatchEvaluationStatus.Completed;

    private Task<bool> HasExcludedRecommendationAsync(Guid viewerId, Guid candidateId, CancellationToken cancellationToken) =>
        dbContext.RecommendationItems.AsNoTracking().AnyAsync(item =>
            item.RecommendationBatch.ViewerUserId == viewerId && item.CandidateUserId == candidateId
            && (item.Decision == RecommendationDecision.Unseen
                || item.Decision == RecommendationDecision.Saved
                || item.Decision == RecommendationDecision.Passed), cancellationToken);

    private static RecommendationItem CreateItem(ScreenedCandidate candidate, int sortOrder)
    {
        var score = candidate.Score.Score ?? throw new InvalidOperationException("A screened candidate must have a compatibility score.");
        var item = new RecommendationItem
        {
            Id = Guid.NewGuid(),
            CandidateUserId = candidate.CandidateUserId,
            SortOrder = sortOrder,
            CompatibilityScore = score,
            EvidenceCoverage = candidate.Score.EvidenceCoverage,
            Decision = RecommendationDecision.Unseen
        };
        foreach (var category in candidate.Explanation.Categories)
        {
            item.ExplanationCategories.Add(new RecommendationExplanationCategory
            {
                QuestionCategoryId = category.Id,
                SortOrder = item.ExplanationCategories.Count
            });
        }
        return item;
    }

    private void DetachBatch(RecommendationBatch batch)
    {
        foreach (var item in batch.Items)
        {
            foreach (var category in item.ExplanationCategories)
                dbContext.Entry(category).State = EntityState.Detached;
            dbContext.Entry(item).State = EntityState.Detached;
        }
        dbContext.Entry(batch).State = EntityState.Detached;
    }

    private Task<bool> HasContactHistoryAsync(Guid viewerId, Guid candidateId, CancellationToken cancellationToken) =>
        dbContext.ContactRequests.AsNoTracking()
            .BlockingHistory(viewerId, timeProvider.GetUtcNow())
            .AnyAsync(request => request.SenderUserId == candidateId || request.RecipientUserId == candidateId, cancellationToken);
}