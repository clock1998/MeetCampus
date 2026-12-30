using MeetCampus.Contracts.Features.Recommendations;

namespace MeetCampus.Client.Features.Recommendations.HttpClients;

public interface IRecommendationClient
{
    Task<RecommendationListResponse> GetCurrentAsync(string culture, CancellationToken cancellationToken = default);
    Task<RecommendationDetailsResponse> GetDetailsAsync(Guid itemId, string culture, CancellationToken cancellationToken = default);
    Task<RecommendationDecisionResponse> SaveAsync(Guid itemId, CancellationToken cancellationToken = default);
    Task<RecommendationDecisionResponse> PassAsync(Guid itemId, CancellationToken cancellationToken = default);
    Task ClearUnavailableSavedAsync(CancellationToken cancellationToken = default);
}
