namespace MeetCampus.Contracts.Features.Recommendations;

/// <summary>Describes a current recommendation using only approved card information.</summary>
public sealed record RecommendationCardResponse(
    Guid ItemId,
    string MatchLabel,
    decimal Coverage,
    IReadOnlyList<string> CategoryNames,
    string? SchoolName,
    bool HasIncomingInterest,
    bool IsSaved,
    string DisplayName);
