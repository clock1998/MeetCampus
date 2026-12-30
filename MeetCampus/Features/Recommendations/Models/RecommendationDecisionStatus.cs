namespace MeetCampus.Features.Recommendations.Models;

public enum RecommendationDecisionStatus
{
    Applied,
    NotFound,
    Unavailable,
    AlreadyDecided,
    SavedLimitReached,
    PendingLimitReached
}
