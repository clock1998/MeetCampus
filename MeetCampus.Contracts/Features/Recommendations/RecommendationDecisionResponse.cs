namespace MeetCampus.Contracts.Features.Recommendations;

/// <summary>Reports the recorded recommendation decision without exposing the candidate's identity.</summary>
public sealed record RecommendationDecisionResponse(Guid ItemId, string Decision);
