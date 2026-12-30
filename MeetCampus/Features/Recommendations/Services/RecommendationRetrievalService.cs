using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data;
using MeetCampus.Data.Matching;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Helpers;
using MeetCampus.Features.Matching.Models;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Profile.Services;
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
        CancellationToken cancellationToken = default,
        string culture = "en")
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var isFrench = CultureHelper.IsFrenchCulture(culture);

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
            .Include(profile => profile.ApplicationUser)
            .Where(profile => candidateIds.Contains(profile.ApplicationUserId))
            .ToDictionaryAsync(profile => profile.ApplicationUserId, cancellationToken);

        var cards = new List<RecommendationCardResponse>();
        var invalidUnseen = new List<RecommendationItem>();

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = timeProvider.GetUtcNow();
            if (!await IsPairSafeAsync(viewer.Id, item.CandidateUserId, now, cancellationToken))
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
                .Select(reference => isFrench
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
                MatchLabelHelper.GetMatchLabel(item.CompatibilityScore).ToString(),
                item.EvidenceCoverage,
                categoryNames,
                profile.School?.Name,
                hasIncomingInterest,
                item.Decision == RecommendationDecision.Saved,
                profile.DisplayName));
        }

        if (invalidUnseen.Count > 0)
            await RemoveInvalidUnseenAsync(viewer, invalidUnseen.Select(item => item.Id).ToArray(), cancellationToken);

        return new RecommendationListResponse(true, cards);
    }

    public async Task<RecommendationDetailsResponse?> GetDetailsAsync(ApplicationUser viewer, Guid itemId, string culture, CancellationToken cancellationToken = default)
    {
        var list = await GetCurrentAsync(viewer, cancellationToken, culture);
        var card = list.Recommendations.SingleOrDefault(item => item.ItemId == itemId);
        if (card is null)
            return null;

        var candidateId = await GetSafeCandidateIdAsync(viewer, itemId, cancellationToken);
        if (candidateId is null)
            return null;

        var imageIds = await dbContext.UserProfileImages.AsNoTracking()
            .Where(image => image.UserProfile.ApplicationUserId == candidateId && !image.IsAvatar)
            .OrderBy(image => image.Id)
            .Select(image => image.Id)
            .ToListAsync(cancellationToken);
        return new RecommendationDetailsResponse(card, imageIds);
    }

    public async Task<string?> GetImageKeyAsync(ApplicationUser viewer, Guid itemId, Guid? imageId, CancellationToken cancellationToken = default)
    {
        var candidateId = await GetSafeCandidateIdAsync(viewer, itemId, cancellationToken);
        if (candidateId is null)
            return null;

        return await dbContext.UserProfileImages.AsNoTracking()
            .Where(image => image.UserProfile.ApplicationUserId == candidateId
                && (imageId == null ? image.IsAvatar : image.Id == imageId))
            .OrderBy(image => image.Id)
            .Select(image => image.ImageKey)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<Guid?> GetSafeCandidateIdAsync(ApplicationUser viewer, Guid itemId, CancellationToken cancellationToken)
    {
        if (!(await accountEligibilityService.GetEligibilityAsync(viewer, cancellationToken)).IsEligibleForDiscoverability)
            return null;

        var candidateId = await dbContext.RecommendationItems.AsNoTracking()
            .Where(item => item.Id == itemId && item.RecommendationBatch.ViewerUserId == viewer.Id
                && (item.Decision == RecommendationDecision.Unseen || item.Decision == RecommendationDecision.Saved))
            .Select(item => (Guid?)item.CandidateUserId)
            .SingleOrDefaultAsync(cancellationToken);
        return candidateId is not null && await IsPairSafeAsync(viewer.Id, candidateId.Value, timeProvider.GetUtcNow(), cancellationToken)
            ? candidateId : null;
    }

    private async Task<bool> IsPairSafeAsync(Guid viewerId, Guid candidateId, DateTimeOffset now, CancellationToken cancellationToken) =>
        !await dbContext.ContactRequests.AsNoTracking()
            .BlockingHistory(viewerId, now)
            .AnyAsync(request => request.SenderUserId == candidateId || request.RecipientUserId == candidateId, cancellationToken)
        && await matchEligibilityService.GetStatusAsync(viewerId, candidateId, cancellationToken) == MatchEvaluationStatus.Completed;

    private async Task RemoveInvalidUnseenAsync(ApplicationUser viewer, Guid[] itemIds, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await RecommendationViewerLock.AcquireAsync(dbContext, viewer.Id, cancellationToken);
        var currentViewer = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == viewer.Id, cancellationToken);
        if (currentViewer is null || !(await accountEligibilityService.GetEligibilityAsync(currentViewer, cancellationToken)).IsEligibleForDiscoverability)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var items = await dbContext.RecommendationItems.AsNoTracking()
            .Where(item => itemIds.Contains(item.Id) && item.RecommendationBatch.ViewerUserId == viewer.Id
                && item.Decision == RecommendationDecision.Unseen)
            .ToListAsync(cancellationToken);
        foreach (var item in items)
        {
            if (!await IsPairSafeAsync(viewer.Id, item.CandidateUserId, timeProvider.GetUtcNow(), cancellationToken)
                || !await dbContext.UserProfiles.AsNoTracking().AnyAsync(profile => profile.ApplicationUserId == item.CandidateUserId, cancellationToken))
            {
                await dbContext.RecommendationItems
                    .Where(current => current.Id == item.Id && current.RecommendationBatch.ViewerUserId == viewer.Id
                        && current.Decision == RecommendationDecision.Unseen)
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }
}
