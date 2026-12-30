using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Auth;

public sealed class CookieAuthenticationTests
{
    [Fact]
    public async Task WhenAnonymousUserRequestsProtectedProfileThenApplicationCookieChallengeIsReturned()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Database=unused;Username=unused;Password=unused"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/api/profile/setup", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/recommendations/availability")]
    [InlineData("/api/recommendations")]
    [InlineData("/api/recommendations/current?culture=fr")]
    public async Task WhenAnonymousUserRequestsRecommendationsThenApplicationCookieChallengeIsReturned(string endpoint)
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Database=unused;Username=unused;Password=unused"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync(endpoint, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
