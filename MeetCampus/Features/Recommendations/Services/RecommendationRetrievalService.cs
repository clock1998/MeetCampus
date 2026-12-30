using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data;
using MeetCampus.Data.Matching;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Models;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Shared;
using Microsoft.EntityFrameworkCore;

namespace MeetCampus.Features.Recommendations.Services;

public sealed class RecommendationRetrievalService(
    ApplicationDbContext dbContext,
    AccountEligibilityService accountEligibilityService,
    MatchEligibilityService matchEligibilityService,
    TimeProvider timeProvider)
{
    public async Task<RecommendationListResponse> GetCurrentAsync(
        ApplicationUser viewer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        var viewerEligibility = await accountEligibilityService.GetEligibilityAsync(viewer, cancellationToken);
        if (!viewerEligibility.IsEligibleForDiscoverability)
            return new RecommendationListResponse(false, []);

        var items = await dbContext.RecommendationItems
            .AsNoTracking()
            .Include(item => item.RecommendationBatch)
            .Include(item => item.ExplanationCategories)
                .ThenInclude(reference => reference.QuestionCategory)
            .Where(item => item.RecommendationBatch.ViewerUserId == viewer.Id
                && (item.Decision == RecommendationDecision.Unseen || item.Decision == RecommendationDecision.Saved))
            .OrderByDescending(item => item.RecommendationBatch.BatchDate)
            .ThenBy(item => item.SortOrder)
            .ThenBy(item => item.CandidateUserId)
            .ToListAsync(cancellationToken);

        var candidateIds = items.Select(item => item.CandidateUserId).Distinct().ToArray();
        var profiles = await dbContext.UserProfiles
            .AsNoTracking()
            .Include(profile => profile.School)
            .Where(profile => candidateIds.Contains(profile.ApplicationUserId))
            .ToDictionaryAsync(profile => profile.ApplicationUserId, cancellationToken);

        var cards = new List<RecommendationCardResponse>();
        var invalidUnseen = new List<RecommendationItem>();

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = timeProvider.GetUtcNow();
            var hasContactHistory = await dbContext.ContactRequests.AsNoTracking()
                .BlockingHistory(viewer.Id, now)
                .AnyAsync(request => request.SenderUserId == item.CandidateUserId
                    || request.RecipientUserId == item.CandidateUserId, cancellationToken);

            var pairStatus = await matchEligibilityService.GetStatusAsync(viewer.Id, item.CandidateUserId, cancellationToken);
            var pairIsSafe = !hasContactHistory && pairStatus == MatchEvaluationStatus.Completed;

            if (!pairIsSafe)
            {
                if (item.Decision == RecommendationDecision.Unseen)
                    invalidUnseen.Add(item);
                continue;
            }

            if (!profiles.TryGetValue(item.CandidateUserId, out var profile))
            {
                if (item.Decision == RecommendationDecision.Unseen)
                    invalidUnseen.Add(item);
                continue;
            }

            var categoryNames = item.ExplanationCategories
                .Where(reference => reference.QuestionCategory is not null)
                .OrderBy(reference => reference.SortOrder)
                .ThenBy(reference => reference.QuestionCategoryId)
                .Select(reference => CultureHelper.IsFrenchCulture()
                    ? reference.QuestionCategory.NameFr
                    : reference.QuestionCategory.NameEn)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray();

            var hasIncomingInterest = await dbContext.ContactRequests.AsNoTracking()
                .ActiveIncoming(viewer.Id, now)
                .AnyAsync(request => request.SenderUserId == item.CandidateUserId, cancellationToken);

            cards.Add(new RecommendationCardResponse(
                item.Id,
                item.CandidateUserId,
                GetMatchLabel(item.CompatibilityScore).ToString(),
                item.EvidenceCoverage,
                categoryNames,
                profile.School?.Name,
                hasIncomingInterest));
        }

        if (invalidUnseen.Count > 0)
        {
            var trackedItems = await dbContext.RecommendationItems
                .Where(item => invalidUnseen.Select(invalid => invalid.Id).Contains(item.Id))
                .ToListAsync(cancellationToken);
            dbContext.RecommendationItems.RemoveRange(trackedItems);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return new RecommendationListResponse(true, cards);
    }

    private static MatchLabel GetMatchLabel(decimal score) => score switch
    {
        >= 80m => MatchLabel.Strong,
        >= 60m => MatchLabel.Good,
        _ => MatchLabel.Potential
    };
}
