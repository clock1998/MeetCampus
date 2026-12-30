namespace MeetCampus.Contracts.Features.Recommendations;

public sealed record RecommendationCardResponse(
    Guid ItemId,
    string MatchLabel,
    decimal Coverage,
    IReadOnlyList<string> CategoryNames,
    string? SchoolName,
    bool HasIncomingInterest);
