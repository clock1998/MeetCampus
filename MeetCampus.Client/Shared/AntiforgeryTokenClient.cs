using MeetCampus.Contracts.Features.Auth;

namespace MeetCampus.Client.Shared;

public sealed class AntiforgeryTokenClient(HttpClient httpClient) : BaseApiClient(httpClient)
{
    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<AntiforgeryResponse>("/api/auth/antiforgery", cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Token))
            throw ApiClientException.FromInvalidResponse("The antiforgery endpoint returned an empty token.");
        return response.Token;
    }
}
