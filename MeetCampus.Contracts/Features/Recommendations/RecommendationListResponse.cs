namespace MeetCampus.Contracts.Features.Recommendations;

public sealed record RecommendationListResponse(
    bool IsAvailable,
    IReadOnlyList<RecommendationCardResponse> Recommendations);
