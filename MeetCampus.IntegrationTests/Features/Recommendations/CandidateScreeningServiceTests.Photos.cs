using System.Net;
using System.Net.Http.Json;
using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data;
using MeetCampus.Data.Matching;
using MeetCampus.Data.Profiles;
using MeetCampus.Data.Safety;
using MeetCampus.Features.Profile.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed partial class CandidateScreeningServiceTests
{
    [Fact]
    public async Task WhenProfilesHaveNoNamesThenRecommendationsUseEmailDefaults()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var profiles = await db.UserProfiles.Where(profile => profile.ApplicationUserId == viewer.Id || profile.ApplicationUserId == candidate.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        foreach (var profile in profiles)
            profile.DisplayName = " ";
        viewer.Email = "viewer.person@example.edu";
        candidate.Email = "jogn.ma@mail.mcgill.ca";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var listResponse = await client.GetAsync("/api/recommendations", TestContext.Current.CancellationToken);
        listResponse.EnsureSuccessStatusCode();
        var list = await listResponse.Content.ReadFromJsonAsync<RecommendationListResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(list);
        Assert.Equal("Jogn", Assert.Single(list.Recommendations).DisplayName);
        using var detailsResponse = await client.GetAsync($"/api/recommendations/{item.Id:D}/details", TestContext.Current.CancellationToken);
        detailsResponse.EnsureSuccessStatusCode();
        var details = await detailsResponse.Content.ReadFromJsonAsync<RecommendationDetailsResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(details);
        Assert.Equal("Jogn", details.Card.DisplayName);
        Assert.Equal(" ", (await db.UserProfiles.AsNoTracking().SingleAsync(profile => profile.ApplicationUserId == candidate.Id, TestContext.Current.CancellationToken)).DisplayName);
    }

    [Fact]
    public async Task WhenOwnerOpensRecommendationThenDetailsAndPhotosArePrivateAndAuthorized()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var (other, _) = await CreateUserAsync(scope.ServiceProvider);
        var candidateProfile = await db.UserProfiles.SingleAsync(profile => profile.ApplicationUserId == candidate.Id, TestContext.Current.CancellationToken);
        candidateProfile.DisplayName = "Alex";
        var avatar = await db.UserProfileImages.SingleAsync(image => image.UserProfileId == candidateProfile.Id, TestContext.Current.CancellationToken);
        var extra = new UserProfileImage { Id = Guid.NewGuid(), UserProfileId = candidateProfile.Id, ImageKey = "private-extra.webp" };
        var foreign = await db.UserProfileImages.SingleAsync(image => image.UserProfile.ApplicationUserId == other.Id, TestContext.Current.CancellationToken);
        db.UserProfileImages.Add(extra);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var reader = new TestImageReader();
        await using var baseFactory = CreateDecisionFactory(db);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(registrations => registrations.AddSingleton<IProfileImageReader>(reader)));
        using var owner = await CreateDecisionClientAsync(factory, viewer.Id);
        using var otherClient = await CreateDecisionClientAsync(factory, other.Id);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

        using var detailsResponse = await owner.GetAsync($"/api/recommendations/{item.Id:D}/details?culture=en", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, detailsResponse.StatusCode);
        Assert.True(detailsResponse.Headers.CacheControl!.Private);
        Assert.True(detailsResponse.Headers.CacheControl.NoStore);
        var json = await detailsResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var details = await detailsResponse.Content.ReadFromJsonAsync<RecommendationDetailsResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(details);
        Assert.Equal("Alex", details.Card.DisplayName);
        Assert.Equal(new[] { extra.Id }, details.ImageIds);
        Assert.DoesNotContain(extra.ImageKey, json, StringComparison.Ordinal);
        Assert.DoesNotContain(candidate.Id.ToString(), json, StringComparison.OrdinalIgnoreCase);
        using var script = await owner.GetAsync("/recommendation-dialog.js", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("showModal", await script.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        using var avatarResponse = await owner.GetAsync($"/api/recommendations/{item.Id:D}/image", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, avatarResponse.StatusCode);
        Assert.Equal("image/webp", avatarResponse.Content.Headers.ContentType!.MediaType);
        Assert.True(avatarResponse.Headers.CacheControl!.Private);
        Assert.True(avatarResponse.Headers.CacheControl.NoStore);
        Assert.Equal(TestImageReader.Content, await avatarResponse.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        using var photoResponse = await owner.GetAsync($"/api/recommendations/{item.Id:D}/images/{extra.Id:D}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, photoResponse.StatusCode);
        Assert.Contains(avatar.ImageKey, reader.Keys);
        Assert.Contains(extra.ImageKey, reader.Keys);

        using var wrongOwner = await otherClient.GetAsync($"/api/recommendations/{item.Id:D}/image", TestContext.Current.CancellationToken);
        using var wrongPhoto = await owner.GetAsync($"/api/recommendations/{item.Id:D}/images/{foreign.Id:D}", TestContext.Current.CancellationToken);
        using var noAuth = await anonymous.GetAsync($"/api/recommendations/{item.Id:D}/image", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongPhoto.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);
        Assert.Equal(2, reader.Keys.Count);
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("passed")]
    [InlineData("opted-out")]
    public async Task WhenRecommendationIsNoLongerSafeThenItsPhotosAndDetailsCannotBeRead(string reason)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        if (reason == "blocked")
            db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = candidate.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow });
        else if (reason == "passed")
            item.Decision = RecommendationDecision.Passed;
        else
            (await db.AccountLifecycles.SingleAsync(lifecycle => lifecycle.ApplicationUserId == candidate.Id, TestContext.Current.CancellationToken)).DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var reader = new TestImageReader();
        await using var baseFactory = CreateDecisionFactory(db);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(registrations => registrations.AddSingleton<IProfileImageReader>(reader)));
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var image = await client.GetAsync($"/api/recommendations/{item.Id:D}/image", TestContext.Current.CancellationToken);
        using var details = await client.GetAsync($"/api/recommendations/{item.Id:D}/details", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, image.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, details.StatusCode);
        Assert.True(image.Headers.CacheControl!.NoStore);
        Assert.Empty(reader.Keys);
    }

    private sealed class TestImageReader : IProfileImageReader
    {
        public static readonly byte[] Content = [1, 2, 3];
        public List<string> Keys { get; } = [];

        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Keys.Add(key);
            return Task.FromResult<byte[]?>(Content);
        }
    }
}
