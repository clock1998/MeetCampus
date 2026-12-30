using MeetCampus.Client.Shared;
using MeetCampus.Contracts.Features.Recommendations;

namespace MeetCampus.Client.Features.Recommendations.HttpClients;

public sealed class RecommendationClient(HttpClient httpClient, AntiforgeryTokenClient antiforgery) : BaseApiClient(httpClient), IRecommendationClient
{
    private const string Endpoint = "/api/recommendations";

    public Task<RecommendationListResponse> GetCurrentAsync(string culture, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(culture);
        return GetAsync<RecommendationListResponse>($"{Endpoint}?culture={Uri.EscapeDataString(culture)}", cancellationToken);
    }

    public Task<RecommendationDetailsResponse> GetDetailsAsync(Guid itemId, string culture, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(culture);
        return GetAsync<RecommendationDetailsResponse>($"{Endpoint}/{itemId:D}/details?culture={Uri.EscapeDataString(culture)}", cancellationToken);
    }

    public Task<RecommendationDecisionResponse> SaveAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        DecideAsync(itemId, "save", cancellationToken);

    public Task<RecommendationDecisionResponse> PassAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        DecideAsync(itemId, "pass", cancellationToken);

    public async Task ClearUnavailableSavedAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Endpoint}/clear-unavailable-saved");
        request.Headers.Add("RequestVerificationToken", await antiforgery.GetTokenAsync(cancellationToken));
        using var response = await SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<RecommendationDecisionResponse> DecideAsync(Guid itemId, string action, CancellationToken cancellationToken)
    {
        var token = await antiforgery.GetTokenAsync(cancellationToken);
        return await PostAsync<object, RecommendationDecisionResponse>($"{Endpoint}/{itemId:D}/{action}", new { },
            request => request.Headers.Add("RequestVerificationToken", token), cancellationToken);
    }
}
