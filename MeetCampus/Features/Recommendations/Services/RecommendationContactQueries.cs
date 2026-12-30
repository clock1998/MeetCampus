using MeetCampus.Data.Contact;

namespace MeetCampus.Features.Recommendations.Services;

internal static class RecommendationContactQueries
{
    public static IQueryable<ContactRequest> BlockingHistory(
        this IQueryable<ContactRequest> requests, Guid viewerId, DateTimeOffset now) =>
        requests.Where(request =>
            (request.SenderUserId == viewerId
                || request.RecipientUserId == viewerId
                    && (request.State != ContactState.Pending || request.ExpiresAt == null || request.ExpiresAt <= now)));

    public static IQueryable<ContactRequest> ActiveIncoming(
        this IQueryable<ContactRequest> requests, Guid viewerId, DateTimeOffset now) =>
        requests.Where(request => request.RecipientUserId == viewerId
            && request.State == ContactState.Pending
            && request.ExpiresAt != null && request.ExpiresAt > now);
}
