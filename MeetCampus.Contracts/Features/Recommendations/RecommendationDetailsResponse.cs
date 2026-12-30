namespace MeetCampus.Contracts.Features.Recommendations;

/// <summary>Contains the details and additional photo identifiers for a current recommendation.</summary>
public sealed record RecommendationDetailsResponse(RecommendationCardResponse Card, IReadOnlyList<Guid> ImageIds);
