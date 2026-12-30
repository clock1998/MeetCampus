using System.Text.Json.Serialization;

namespace MeetCampus.Contracts.Features.Recommendations;

public sealed record RecommendationListResponse(
    bool IsAvailable,
    IReadOnlyList<RecommendationCardResponse> Recommendations)
{
    [JsonIgnore]
    public IReadOnlyList<RecommendationCardResponse> Cards => Recommendations;

    [JsonIgnore]
    public IReadOnlyList<RecommendationCardResponse> Items => Recommendations;
}
