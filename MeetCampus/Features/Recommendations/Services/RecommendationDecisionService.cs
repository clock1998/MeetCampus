using MeetCampus.Configuration;
using MeetCampus.Data;
using MeetCampus.Data.Contact;
using MeetCampus.Data.Matching;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Models;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Recommendations.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MeetCampus.Features.Recommendations.Services;

public sealed class RecommendationDecisionService(
    ApplicationDbContext dbContext,
    MatchEligibilityService matchEligibilityService,
    AccountEligibilityService accountEligibilityService,
    IOptions<MatchingOptions> matchingOptions,
    IOptions<ContactOptions> contactOptions,
    TimeProvider timeProvider)
{
    public async Task<RecommendationDecisionStatus> DecideAsync(
        Guid viewerId, Guid itemId, RecommendationDecision decision, CancellationToken cancellationToken = default)
    {
        if (viewerId == Guid.Empty)
            throw new ArgumentException("A viewer ID is required.", nameof(viewerId));
        if (decision is not (RecommendationDecision.Saved or RecommendationDecision.Passed or RecommendationDecision.Interested))
            throw new ArgumentOutOfRangeException(nameof(decision));

        var candidateId = await dbContext.RecommendationItems.AsNoTracking()
            .Where(item => item.Id == itemId && item.RecommendationBatch.ViewerUserId == viewerId)
            .Select(item => (Guid?)item.CandidateUserId)
            .SingleOrDefaultAsync(cancellationToken);
        if (candidateId is null)
            return RecommendationDecisionStatus.NotFound;

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var firstId = viewerId.CompareTo(candidateId.Value) <= 0 ? viewerId : candidateId.Value;
        var secondId = firstId == viewerId ? candidateId.Value : viewerId;
        await RecommendationViewerLock.AcquireAsync(dbContext, firstId, cancellationToken);
        if (secondId != firstId)
            await RecommendationViewerLock.AcquireAsync(dbContext, secondId, cancellationToken);

        var item = await dbContext.RecommendationItems.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == itemId && item.RecommendationBatch.ViewerUserId == viewerId, cancellationToken);
        if (item is null || item.CandidateUserId != candidateId.Value)
            return RecommendationDecisionStatus.NotFound;
        if (item.Decision == decision)
            return RecommendationDecisionStatus.Applied;
        if (item.Decision is not (RecommendationDecision.Unseen or RecommendationDecision.Saved))
            return RecommendationDecisionStatus.AlreadyDecided;

        var now = timeProvider.GetUtcNow();
        var hasBlockingHistory = await dbContext.ContactRequests.AsNoTracking()
            .BlockingHistory(viewerId, now)
            .AnyAsync(request => request.SenderUserId == candidateId || request.RecipientUserId == candidateId, cancellationToken);
        if (hasBlockingHistory || await matchEligibilityService.GetStatusAsync(viewerId, candidateId.Value, cancellationToken) != MatchEvaluationStatus.Completed)
            return RecommendationDecisionStatus.Unavailable;

        if (decision == RecommendationDecision.Saved
            && await dbContext.RecommendationItems.AsNoTracking().CountAsync(
                current => current.RecommendationBatch.ViewerUserId == viewerId && current.Decision == RecommendationDecision.Saved,
                cancellationToken) >= matchingOptions.Value.MaxSavedRecommendations)
            return RecommendationDecisionStatus.SavedLimitReached;

        ContactRequest? contactRequest = null;
        if (decision == RecommendationDecision.Interested
            && !await dbContext.ContactRequests.AsNoTracking().ActiveIncoming(viewerId, now)
                .AnyAsync(request => request.SenderUserId == candidateId.Value, cancellationToken))
        {
            var pendingCount = await dbContext.ContactRequests.AsNoTracking().CountAsync(request =>
                request.SenderUserId == viewerId && request.State == ContactState.Pending
                && request.ExpiresAt != null && request.ExpiresAt > now, cancellationToken);
            if (pendingCount >= contactOptions.Value.MaxPendingOutbound)
                return RecommendationDecisionStatus.PendingLimitReached;

            var sharedIntents = await dbContext.UserProfileIntentions.AsNoTracking()
                .Where(intent => intent.UserProfile.ApplicationUserId == viewerId
                    && dbContext.UserProfileIntentions.Any(other => other.UserProfile.ApplicationUserId == candidateId.Value
                        && other.UserIntentionId == intent.UserIntentionId))
                .Select(intent => new { intent.UserIntentionId, intent.UserIntention.Code })
                .ToListAsync(cancellationToken);
            var selected = sharedIntents.OrderBy(intent => intent.Code switch
            {
                "study-partner" => 0,
                "activity-partner" => 1,
                "friendship" => 2,
                "dating" => 3,
                _ => throw new InvalidOperationException("A selected intent does not have a compatibility rule.")
            }).FirstOrDefault();
            if (selected is null)
                return RecommendationDecisionStatus.Unavailable;

            contactRequest = new ContactRequest
            {
                Id = Guid.NewGuid(), SenderUserId = viewerId, RecipientUserId = candidateId.Value,
                SenderIntentId = selected.UserIntentionId, RecipientIntentId = selected.UserIntentionId,
                State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(contactOptions.Value.PendingExpiryDays)
            };
        }

        var changed = await dbContext.RecommendationItems
            .Where(current => current.Id == itemId && current.RecommendationBatch.ViewerUserId == viewerId
                && current.CandidateUserId == candidateId.Value && current.Decision == item.Decision)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(current => current.Decision, decision)
                .SetProperty(current => current.DecidedAt, now), cancellationToken);
        if (changed != 1)
            throw new InvalidOperationException("The recommendation changed while its decision was being recorded.");

        if (contactRequest is not null)
        {
            dbContext.ContactRequests.Add(contactRequest);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return RecommendationDecisionStatus.Applied;
    }

    public async Task<RecommendationDecisionStatus> ClearUnavailableSavedAsync(Guid viewerId, CancellationToken cancellationToken = default)
    {
        if (viewerId == Guid.Empty)
            throw new ArgumentException("A viewer ID is required.", nameof(viewerId));

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await RecommendationViewerLock.AcquireAsync(dbContext, viewerId, cancellationToken);
        var viewer = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == viewerId, cancellationToken);
        if (viewer is null || !(await accountEligibilityService.GetEligibilityAsync(viewer, cancellationToken)).IsEligibleForDiscoverability)
            return RecommendationDecisionStatus.Unavailable;

        var items = await dbContext.RecommendationItems.AsNoTracking()
            .Where(item => item.RecommendationBatch.ViewerUserId == viewerId && item.Decision == RecommendationDecision.Saved)
            .Select(item => new { item.Id, item.CandidateUserId })
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var item in items)
        {
            var hasBlockingHistory = await dbContext.ContactRequests.AsNoTracking().BlockingHistory(viewerId, now)
                .AnyAsync(request => request.SenderUserId == item.CandidateUserId || request.RecipientUserId == item.CandidateUserId, cancellationToken);
            var eligible = !hasBlockingHistory
                && await matchEligibilityService.GetStatusAsync(viewerId, item.CandidateUserId, cancellationToken) == MatchEvaluationStatus.Completed
                && await dbContext.UserProfiles.AsNoTracking().AnyAsync(profile => profile.ApplicationUserId == item.CandidateUserId, cancellationToken);
            if (!eligible)
            {
                await dbContext.RecommendationItems
                    .Where(current => current.Id == item.Id && current.RecommendationBatch.ViewerUserId == viewerId
                        && current.Decision == RecommendationDecision.Saved)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(current => current.Decision, RecommendationDecision.Passed)
                        .SetProperty(current => current.DecidedAt, now), cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return RecommendationDecisionStatus.Applied;
    }
}
