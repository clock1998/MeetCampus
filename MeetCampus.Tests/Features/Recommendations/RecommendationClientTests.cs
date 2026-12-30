using System.Net;
using System.Net.Http.Json;
using MeetCampus.Client.Features.Auth.HttpClients;
using MeetCampus.Client.Features.Recommendations.HttpClients;
using MeetCampus.Client.Shared;
using MeetCampus.Contracts.Features.Auth;
using MeetCampus.Contracts.Features.Recommendations;
using Xunit;

namespace MeetCampus.Tests.Features.Recommendations;

public sealed class RecommendationClientTests
{
    [Fact]
    public async Task WhenCallingRecommendationActionsThenEachUsesAFreshAntiforgeryToken()
    {
        var itemId = Guid.NewGuid();
        var handler = new RecordingHandler(itemId);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new RecommendationClient(http, new AntiforgeryTokenClient(http));

        var list = await client.GetCurrentAsync("fr", TestContext.Current.CancellationToken);
        var saved = await client.SaveAsync(itemId, TestContext.Current.CancellationToken);
        var passed = await client.PassAsync(itemId, TestContext.Current.CancellationToken);
        await client.ClearUnavailableSavedAsync(TestContext.Current.CancellationToken);

        Assert.True(list.IsAvailable);
        Assert.Equal("Saved", saved.Decision);
        Assert.Equal("Passed", passed.Decision);
        Assert.Equal(new[] { "/api/recommendations?culture=fr", "/api/auth/antiforgery", $"/api/recommendations/{itemId:D}/save", "/api/auth/antiforgery", $"/api/recommendations/{itemId:D}/pass", "/api/auth/antiforgery", "/api/recommendations/clear-unavailable-saved" }, handler.Paths);
        Assert.Equal(new[] { "token-1", "token-2", "token-3" }, handler.PostTokens);
    }

    [Fact]
    public async Task WhenDetailsAreRequestedThenCultureAndItemAreSentAndDetailsAreReturned()
    {
        var itemId = Guid.NewGuid();
        var handler = new RecordingHandler(itemId);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new RecommendationClient(http, new AntiforgeryTokenClient(http));

        var details = await client.GetDetailsAsync(itemId, "fr", TestContext.Current.CancellationToken);

        Assert.Equal("Alex", details.Card.DisplayName);
        Assert.Equal(new[] { $"/api/recommendations/{itemId:D}/details?culture=fr" }, handler.Paths);
        Assert.Empty(handler.PostTokens);
    }

    [Fact]
    public async Task WhenAuthenticationChangesThenAuthClientFetchesANewTokenForTheNextRequest()
    {
        var handler = new RecordingHandler(Guid.Empty);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new AuthClient(http, new AntiforgeryTokenClient(http));

        await client.LoginAsync(new LoginRequest("member@example.edu", "password", false), TestContext.Current.CancellationToken);
        await client.LogoutAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "token-1", "token-2" }, handler.PostTokens);
        Assert.Equal(new[] { "/api/auth/antiforgery", "/api/auth/login", "/api/auth/antiforgery", "/api/auth/logout" }, handler.Paths);
    }

    [Fact]
    public async Task WhenAntiforgeryTokenIsEmptyThenTheDecisionIsNotSent()
    {
        var handler = new EmptyTokenHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new RecommendationClient(http, new AntiforgeryTokenClient(http));

        await Assert.ThrowsAsync<ApiClientException>(() => client.SaveAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.RequestCount);
    }

    private sealed class EmptyTokenHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AntiforgeryResponse(string.Empty)) });
        }
    }

    private sealed class RecordingHandler(Guid itemId) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string> PostTokens { get; } = [];
        private int tokenCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.PathAndQuery;
            Paths.Add(path);
            if (request.Method == HttpMethod.Post)
                PostTokens.Add(request.Headers.GetValues("RequestVerificationToken").Single());
            var response = path switch
            {
                "/api/auth/antiforgery" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AntiforgeryResponse($"token-{++tokenCount}")) },
                "/api/recommendations?culture=fr" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RecommendationListResponse(true, [])) },
                var value when value == $"/api/recommendations/{itemId:D}/details?culture=fr" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RecommendationDetailsResponse(new RecommendationCardResponse(itemId, "Good", 1m, [], null, false, false, "Alex"), [])) },
                var value when value.EndsWith("/save", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RecommendationDecisionResponse(itemId, "Saved")) },
                var value when value.EndsWith("/pass", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RecommendationDecisionResponse(itemId, "Passed")) },
                "/api/auth/login" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new LoginResponse(true, false, false, null)) },
                "/api/auth/logout" or "/api/recommendations/clear-unavailable-saved" => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
            return Task.FromResult(response);
        }
    }
}
