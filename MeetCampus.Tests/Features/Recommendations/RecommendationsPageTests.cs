using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using MeetCampus.Client.Features.Recommendations.HttpClients;
using MeetCampus.Client.Shared;
using RecommendationsPage = MeetCampus.Client.Features.Recommendations.Pages.Recommendations;
using MeetCampus.Contracts.Features.Recommendations;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace MeetCampus.Tests.Features.Recommendations;

public sealed class RecommendationsPageTests
{
    [Theory]
    [InlineData(true, "No recommendations right now.")]
    [InlineData(false, "Check your onboarding status")]
    public async Task WhenListIsEmptyOrUnavailableThenTheCorrespondingStateIsRendered(bool available, string expected)
    {
        var html = await RenderAsync(new RecommendationListResponse(available, []), "en");

        Assert.Contains(expected, html, StringComparison.Ordinal);
        Assert.Contains("role=\"status\" aria-live=\"polite\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenLoadingFailsThenAnErrorAndRetryButtonAreRendered()
    {
        var html = await RenderAsync(new RecommendationListResponse(true, []), "en", HttpStatusCode.ServiceUnavailable);

        Assert.Contains("Could not load recommendations", html, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Contains("Try again", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No recommendations right now", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenCardIsUnseenThenSavePassAndIncomingInterestAreRendered()
    {
        var card = new RecommendationCardResponse(Guid.NewGuid(), "Good", 1m, [], null, true, false, "Alex");

        var html = await RenderAsync(new RecommendationListResponse(true, [card]), "en");

        Assert.Contains("Alex", html, StringComparison.Ordinal);
        Assert.Contains($"/api/recommendations/{card.ItemId:D}/image", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Good match", html, StringComparison.Ordinal);
        Assert.Contains("They have shown interest in you.", html, StringComparison.Ordinal);
        Assert.Contains(">Save</button>", html, StringComparison.Ordinal);
        Assert.Contains(">Pass</button>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Saved</p>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "Saved")]
    [InlineData("fr", "Enregistr")]
    public async Task WhenCardIsAvailableThenOnlyNameAndAvatarAreShownBeforeOpening(string culture, string saved)
    {
        var card = new RecommendationCardResponse(Guid.NewGuid(), "Strong", 1m, ["Study"], "Campus", true, true, "Alex");

        var html = await RenderAsync(new RecommendationListResponse(true, [card]), culture);

        Assert.Contains("Alex", html, StringComparison.Ordinal);
        Assert.Contains(saved, html, StringComparison.Ordinal);
        Assert.DoesNotContain("Campus", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Study", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Strong match", html, StringComparison.Ordinal);
        Assert.Contains($"/api/recommendations/{card.ItemId:D}/image", html, StringComparison.Ordinal);
        Assert.DoesNotContain("/interest", html, StringComparison.Ordinal);
        Assert.Contains("<button", html, StringComparison.Ordinal);
    }

    private static async Task<string> RenderAsync(RecommendationListResponse response, string culture, HttpStatusCode status = HttpStatusCode.OK)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using var http = new HttpClient(new ListHandler(response, status)) { BaseAddress = new Uri("https://localhost") };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            services.AddSingleton<IJSRuntime, TestJsRuntime>();
            services.AddSingleton<IRecommendationClient>(new RecommendationClient(http, new AntiforgeryTokenClient(http)));
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var rendered = await renderer.RenderComponentAsync<RecommendationsPage>();
                return rendered.ToHtmlString();
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private sealed class ListHandler(RecommendationListResponse response, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(response) });
    }

    private sealed class TestJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("Unexpected JavaScript call.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new InvalidOperationException("Unexpected JavaScript call.");
    }
}
