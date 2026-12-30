using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MeetCampus.Configuration;
using MeetCampus.Contracts.Features.Administration;
using MeetCampus.Contracts.Features.Auth;
using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data;
using MeetCampus.Data.Contact;
using MeetCampus.Data.Matching;
using MeetCampus.Data.Profiles;
using MeetCampus.Data.Questionnaire;
using MeetCampus.Data.Safety;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Recommendations.Models;
using MeetCampus.Features.Recommendations.Services;
using MeetCampus.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed partial class CandidateScreeningServiceTests(PostgreSqlContainerFixture fixture) : IClassFixture<PostgreSqlContainerFixture>
{
    private static readonly Guid FriendshipIntentId = Guid.Parse("30000000-0000-0000-0000-000000000001");

    [Theory]
    [InlineData(ContactState.Pending, false)]
    [InlineData(ContactState.Accepted, true)]
    [InlineData(ContactState.Expired, false)]
    [InlineData(ContactState.Cancelled, true)]
    [InlineData(ContactState.Blocked, false)]
    public async Task WhenContactHistoryExistsInEitherDirectionThenCandidateIsExcluded(ContactState state, bool candidateSentRequest)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(),
            SenderUserId = candidateSentRequest ? candidate.Id : viewer.Id,
            RecipientUserId = candidateSentRequest ? viewer.Id : candidate.Id,
            SenderIntentId = FriendshipIntentId,
            RecipientIntentId = FriendshipIntentId,
            State = state,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateScreeningService(scope.ServiceProvider).ScreenAsync(viewer, TestContext.Current.CancellationToken);

        Assert.True(result.ViewerIsEligible);
        Assert.Empty(result.Candidates);
    }

    [Theory]
    [InlineData(ContactState.Pending, true, 60, true)]
    [InlineData(ContactState.Pending, false, 60, false)]
    [InlineData(ContactState.Pending, true, 0, false)]
    [InlineData(ContactState.Pending, true, -60, false)]
    [InlineData(ContactState.Pending, true, null, false)]
    [InlineData(ContactState.Accepted, true, 60, false)]
    [InlineData(ContactState.Accepted, false, 60, false)]
    [InlineData(ContactState.Expired, true, 60, false)]
    [InlineData(ContactState.Expired, false, 60, false)]
    [InlineData(ContactState.Cancelled, true, 60, false)]
    [InlineData(ContactState.Cancelled, false, 60, false)]
    [InlineData(ContactState.Blocked, true, 60, false)]
    [InlineData(ContactState.Blocked, false, 60, false)]
    public async Task WhenContactHistoryIsCheckedThenScreeningAndRetrievalApplyTheSameRule(
        ContactState state, bool incoming, int? expirySeconds, bool expectedVisible)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = incoming ? candidate.Id : viewer.Id,
            RecipientUserId = incoming ? viewer.Id : candidate.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = state, CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expirySeconds.HasValue ? clock.UtcNow.AddSeconds(expirySeconds.Value) : null
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var screened = await CreateScreeningService(scope.ServiceProvider, clock).ScreenAsync(viewer, TestContext.Current.CancellationToken);
        Assert.True(screened.ViewerIsEligible);
        Assert.Equal(expectedVisible ? new[] { candidate.Id } : [], screened.Candidates.Select(item => item.CandidateUserId));

        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), CreatedAt = clock.UtcNow };
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = candidate.Id, Decision = RecommendationDecision.Unseen });
        db.RecommendationBatches.Add(batch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var retrieval = new RecommendationRetrievalService(db, account, new MatchEligibilityService(db, account), clock);

        var result = await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken);
        Assert.True(result.IsAvailable);
        if (expectedVisible)
        {
            var card = Assert.Single(result.Recommendations);
            Assert.Equal(Assert.Single(batch.Items).Id, card.ItemId);
            Assert.True(card.HasIncomingInterest);
            Assert.True(await db.RecommendationItems.AnyAsync(TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Empty(result.Recommendations);
            Assert.False(await db.RecommendationItems.AnyAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task WhenHistoryConflictsThenItOverridesIncomingInterestAndOrdinaryCardsAreNotMarked()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (ordinary, _) = await CreateUserAsync(scope.ServiceProvider);
        var (conflicting, _) = await CreateUserAsync(scope.ServiceProvider);
        var (saved, _) = await CreateUserAsync(scope.ServiceProvider);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        foreach (var user in new[] { viewer, ordinary, conflicting, saved })
            AddAnswer(db, user, question, "yes");
        foreach (var sender in new[] { conflicting, saved })
            db.ContactRequests.Add(new ContactRequest
            {
                Id = Guid.NewGuid(), SenderUserId = sender.Id, RecipientUserId = viewer.Id,
                SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
                State = ContactState.Pending, CreatedAt = clock.UtcNow, ExpiresAt = clock.UtcNow.AddDays(1)
            });
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = viewer.Id, RecipientUserId = conflicting.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = ContactState.Cancelled, CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var screened = await CreateScreeningService(scope.ServiceProvider, clock).ScreenAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { saved.Id, ordinary.Id }, screened.Candidates.Select(item => item.CandidateUserId));

        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), CreatedAt = clock.UtcNow };
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = ordinary.Id, SortOrder = 0, Decision = RecommendationDecision.Unseen });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = conflicting.Id, SortOrder = 1, Decision = RecommendationDecision.Unseen });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = saved.Id, SortOrder = 2, Decision = RecommendationDecision.Saved });
        db.RecommendationBatches.Add(batch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var retrieval = new RecommendationRetrievalService(db, account, new MatchEligibilityService(db, account), clock);

        var result = await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(batch.Items.Where(item => item.CandidateUserId != conflicting.Id).OrderBy(item => item.SortOrder).Select(item => item.Id), result.Recommendations.Select(card => card.ItemId));
        Assert.False(result.Recommendations[0].HasIncomingInterest);
        Assert.True(result.Recommendations[1].HasIncomingInterest);
        Assert.False(await db.RecommendationItems.AnyAsync(item => item.CandidateUserId == conflicting.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenAuthenticatedViewerReadsRecommendationsThenIncomingInterestIsReturned()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        var now = DateTimeOffset.UtcNow;
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = candidate.Id, RecipientUserId = viewer.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(1)
        });
        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime), CreatedAt = now };
        var item = new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = candidate.Id, Decision = RecommendationDecision.Unseen, CompatibilityScore = 80m, EvidenceCoverage = 1m };
        item.ExplanationCategories.Add(new RecommendationExplanationCategory { QuestionCategoryId = question.CategoryId, SortOrder = 0 });
        batch.Items.Add(item);
        var category = await db.QuestionCategories.SingleAsync(category => category.Id == question.CategoryId, TestContext.Current.CancellationToken);
        category.NameEn = "Interests";
        category.NameFr = "Interets";
        db.RecommendationBatches.Add(batch);
        await AddInboundRequestsAsync(db, viewer.Id, 4, now);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", db.Database.GetConnectionString());
            builder.UseSetting("Matching:StartRecommendationWorkerAtLaunch", "false");
        });
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, viewer.Id.ToString())], IdentityConstants.ApplicationScheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now.AddHours(1) }, IdentityConstants.ApplicationScheme);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}");

        using var availabilityResponse = await client.GetAsync("/api/recommendations/availability", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, availabilityResponse.StatusCode);
        var availability = await availabilityResponse.Content.ReadFromJsonAsync<RecommendationAvailabilityResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(availability);
        Assert.True(availability.IsAvailable);

        using var response = await client.GetAsync("/api/recommendations/current", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<RecommendationListResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(payload);
        var card = Assert.Single(payload.Recommendations);
        Assert.Equal(item.Id, card.ItemId);
        Assert.True(card.HasIncomingInterest);
        Assert.Equal("Strong", card.MatchLabel);
        Assert.Equal(new[] { "Interests" }, card.CategoryNames);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var root = json.RootElement;
        Assert.Equal(new[] { "isAvailable", "recommendations" }, root.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(new[] { "categoryNames", "coverage", "displayName", "hasIncomingInterest", "isSaved", "itemId", "matchLabel", "schoolName" }, root.GetProperty("recommendations")[0].EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal("Member", card.DisplayName);
        Assert.DoesNotContain(candidate.Id.ToString(), root.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(candidate.Email!, root.GetRawText(), StringComparison.OrdinalIgnoreCase);

        using var frenchResponse = await client.GetAsync("/api/recommendations?culture=fr", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, frenchResponse.StatusCode);
        var french = await frenchResponse.Content.ReadFromJsonAsync<RecommendationListResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(french);
        Assert.Equal(new[] { "Interets" }, Assert.Single(french.Recommendations).CategoryNames);
        using var unsupportedResponse = await client.GetAsync("/api/recommendations/current?culture=de", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedResponse.StatusCode);
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("safe")]
    [InlineData("viewer-ineligible")]
    [InlineData("unchanged")]
    public async Task WhenCleanupWaitsForViewerLockThenItRechecksCurrentState(string change)
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(setup.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        var block = new UserBlock { Id = Guid.NewGuid(), BlockerUserId = candidate.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow };
        db.UserBlocks.Add(block);
        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(DateTime.UtcNow), CreatedAt = DateTimeOffset.UtcNow };
        var item = new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = candidate.Id, Decision = RecommendationDecision.Unseen };
        batch.Items.Add(item);
        db.RecommendationBatches.Add(batch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        lockCommand.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await lockCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var retrievalScope = services.CreateAsyncScope();
        var retrievalDb = retrievalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var account = retrievalScope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var retrieval = new RecommendationRetrievalService(retrievalDb, account, new MatchEligibilityService(retrievalDb, account), TimeProvider.System);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = retrieval.GetCurrentAsync(viewer, timeout.Token);
        await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitor.OpenAsync(timeout.Token);
        await using var waiting = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%')", monitor);
        while (!(bool)(await waiting.ExecuteScalarAsync(timeout.Token))!)
            await Task.Delay(50, timeout.Token);

        if (change == "saved")
            item.Decision = RecommendationDecision.Saved;
        else if (change == "safe")
            db.UserBlocks.Remove(block);
        else if (change == "viewer-ineligible")
            (await db.AccountLifecycles.SingleAsync(lifecycle => lifecycle.ApplicationUserId == viewer.Id, timeout.Token)).DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(timeout.Token);
        await transaction.CommitAsync(timeout.Token);

        Assert.Empty((await pending).Recommendations);
        var persisted = await db.RecommendationItems.AsNoTracking().SingleOrDefaultAsync(current => current.Id == item.Id, timeout.Token);
        if (change == "unchanged")
            Assert.Null(persisted);
        else
        {
            Assert.NotNull(persisted);
            Assert.Equal(change == "saved" ? RecommendationDecision.Saved : RecommendationDecision.Unseen, persisted.Decision);
        }
    }

    [Fact]
    public async Task WhenReadingRecommendationsThenOnlyOwnCurrentItemsAreReturnedWithCorrectLabelBoundaries()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (otherViewer, _) = await CreateUserAsync(scope.ServiceProvider);
        var (first, _) = await CreateUserAsync(scope.ServiceProvider);
        var (second, _) = await CreateUserAsync(scope.ServiceProvider);
        var (third, _) = await CreateUserAsync(scope.ServiceProvider);
        var (fourth, _) = await CreateUserAsync(scope.ServiceProvider);
        var (passed, _) = await CreateUserAsync(scope.ServiceProvider);
        foreach (var user in new[] { viewer, otherViewer, first, second, third, fourth, passed })
            AddAnswer(db, user, question, "yes");
        var now = DateTimeOffset.UtcNow;
        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime), CreatedAt = now };
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = first.Id, SortOrder = 0, Decision = RecommendationDecision.Unseen, CompatibilityScore = 59.99m });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = second.Id, SortOrder = 1, Decision = RecommendationDecision.Saved, CompatibilityScore = 60m });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = third.Id, SortOrder = 2, Decision = RecommendationDecision.Unseen, CompatibilityScore = 79.99m });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = fourth.Id, SortOrder = 3, Decision = RecommendationDecision.Saved, CompatibilityScore = 80m });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = passed.Id, SortOrder = 4, Decision = RecommendationDecision.Passed, CompatibilityScore = 100m });
        db.RecommendationBatches.Add(batch);
        var otherBatch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = otherViewer.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime), CreatedAt = now };
        otherBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = viewer.Id, Decision = RecommendationDecision.Unseen });
        db.RecommendationBatches.Add(otherBatch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var retrieval = new RecommendationRetrievalService(db, account, new MatchEligibilityService(db, account), TimeProvider.System);

        var response = await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken);
        Assert.True(response.IsAvailable);
        Assert.Equal(batch.Items.Where(item => item.Decision != RecommendationDecision.Passed).OrderBy(item => item.SortOrder).Select(item => item.Id), response.Recommendations.Select(card => card.ItemId));
        Assert.Equal(new[] { "Potential", "Good", "Good", "Strong" }, response.Recommendations.Select(card => card.MatchLabel));
        Assert.DoesNotContain(response.Recommendations, card => card.ItemId == Assert.Single(otherBatch.Items).Id);
    }

    [Fact]
    public async Task WhenSavedRecommendationIsBlockedThenItIsHiddenButNotDeleted()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = viewer.Id, BlockedUserId = candidate.Id, CreatedAt = DateTimeOffset.UtcNow });
        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(DateTime.UtcNow), CreatedAt = DateTimeOffset.UtcNow };
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = candidate.Id, Decision = RecommendationDecision.Saved });
        db.RecommendationBatches.Add(batch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var retrieval = new RecommendationRetrievalService(db, account, new MatchEligibilityService(db, account), TimeProvider.System);

        Assert.Empty((await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken)).Recommendations);
        Assert.True(await db.RecommendationItems.AnyAsync(item => item.Decision == RecommendationDecision.Saved, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenViewerReachesIncomingThresholdThenExistingRecommendationsRemainAndBatchGenerationResumesAfterWindow()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (requester, _) = await CreateUserAsync(scope.ServiceProvider);
        var (saved, _) = await CreateUserAsync(scope.ServiceProvider);
        var (newCandidate, _) = await CreateUserAsync(scope.ServiceProvider);
        foreach (var user in new[] { viewer, requester, saved, newCandidate })
            AddAnswer(db, user, question, "yes");
        var now = DateTimeOffset.UtcNow;
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = requester.Id, RecipientUserId = viewer.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(1)
        });
        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime.AddDays(-1)), CreatedAt = now.AddDays(-1) };
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = requester.Id, SortOrder = 0, Decision = RecommendationDecision.Unseen });
        batch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = saved.Id, SortOrder = 1, Decision = RecommendationDecision.Saved });
        db.RecommendationBatches.Add(batch);
        await AddInboundRequestsAsync(db, viewer.Id, 4, now);
        await AddInboundRequestsAsync(db, requester.Id, 5, now);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var matching = new MatchEligibilityService(db, account);
        var retrieval = new RecommendationRetrievalService(db, account, matching, TimeProvider.System);
        var batchService = CreateBatchService(scope.ServiceProvider, 1, 3);

        var eligibility = await account.GetEligibilityAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(AccountEligibilityFailure.RecipientCapacityReached, eligibility.Failures);
        Assert.True(eligibility.IsEligibleForDiscoverability);
        Assert.False(eligibility.IsEligibleForRecommendationGeneration);
        Assert.True(await matching.IsEligibleForMatchingAsync(viewer, requester, TestContext.Current.CancellationToken));
        var current = await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken);
        Assert.True(current.IsAvailable);
        Assert.Equal(batch.Items.OrderBy(item => item.SortOrder).Select(item => item.Id), current.Recommendations.Select(card => card.ItemId));
        Assert.True(current.Recommendations[0].HasIncomingInterest);
        Assert.False(current.Recommendations[1].HasIncomingInterest);
        Assert.Equal(BatchCreationStatus.ViewerIneligible, await batchService.CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));
        Assert.Equal(1, await db.RecommendationBatches.CountAsync(TestContext.Current.CancellationToken));

        var lifecycle = await db.AccountLifecycles.SingleAsync(item => item.ApplicationUserId == viewer.Id, TestContext.Current.CancellationToken);
        lifecycle.DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.False((await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken)).IsAvailable);
        Assert.Equal(2, await db.RecommendationItems.CountAsync(TestContext.Current.CancellationToken));
        lifecycle.DiscoverabilityOptIn = true;
        var olderRequests = await db.ContactRequests.Where(request => request.RecipientUserId == viewer.Id && request.SenderUserId != requester.Id).ToListAsync(TestContext.Current.CancellationToken);
        foreach (var request in olderRequests)
            request.CreatedAt = now.AddDays(-8);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        eligibility = await account.GetEligibilityAsync(viewer, TestContext.Current.CancellationToken);
        Assert.True(eligibility.IsEligibleForRecommendationGeneration);
        Assert.Equal(BatchCreationStatus.Created, await batchService.CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));
        var newItem = await db.RecommendationItems.AsNoTracking().SingleAsync(item => item.RecommendationBatchId != batch.Id, TestContext.Current.CancellationToken);
        Assert.Equal(newCandidate.Id, newItem.CandidateUserId);
    }

    [Fact]
    public async Task WhenIncomingCountReachesThresholdThenGenerationResumesAfterRollingWindow()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _) = await CreateUserAsync(scope.ServiceProvider);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        await AddInboundRequestsAsync(db, viewer.Id, 4, now);
        Assert.True(await account.HasRecipientCapacityAsync(viewer.Id, now, TestContext.Current.CancellationToken));
        await AddInboundRequestsAsync(db, viewer.Id, 1, now);
        Assert.False(await account.HasRecipientCapacityAsync(viewer.Id, now, TestContext.Current.CancellationToken));
        await AddInboundRequestsAsync(db, viewer.Id, 1, now);
        Assert.False(await account.HasRecipientCapacityAsync(viewer.Id, now.AddDays(7), TestContext.Current.CancellationToken));
        Assert.True(await account.HasRecipientCapacityAsync(viewer.Id, now.AddDays(7).AddTicks(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenIncomingThresholdIsReachedAfterScreeningThenBatchIsNotCreated()
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(setup.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        lockCommand.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await lockCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var generationScope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var generation = CreateBatchService(generationScope.ServiceProvider, 1, 1).CreateDailyBatchAsync(viewer, timeout.Token);
        await using var monitorConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitorConnection.OpenAsync(timeout.Token);
        await using var waitingCommand = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%')", monitorConnection);
        while (!(bool)(await waitingCommand.ExecuteScalarAsync(timeout.Token))!)
            await Task.Delay(50, timeout.Token);

        await AddInboundRequestsAsync(db, viewer.Id, 5, DateTimeOffset.UtcNow);
        await transaction.CommitAsync(timeout.Token);
        Assert.Equal(BatchCreationStatus.ViewerIneligible, await generation);
        Assert.False(await db.RecommendationBatches.AnyAsync(timeout.Token));
    }

    [Fact]
    public async Task WhenCandidateReachesIncomingThresholdThenTheyRemainDiscoverableButOtherRestrictionsStillApply()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        await AddInboundRequestsAsync(db, candidate.Id, 5, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var account = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var eligibility = await account.GetEligibilityAsync(candidate, TestContext.Current.CancellationToken);
        Assert.Equal(AccountEligibilityFailure.RecipientCapacityReached, eligibility.Failures);
        Assert.True(eligibility.IsEligibleForDiscoverability);
        var screening = await CreateScreeningService(scope.ServiceProvider).ScreenAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(candidate.Id, Assert.Single(screening.Candidates).CandidateUserId);
        Assert.Equal(BatchCreationStatus.Created, await CreateBatchService(scope.ServiceProvider, 1, 1).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));
        var retrieval = new RecommendationRetrievalService(db, account, new MatchEligibilityService(db, account), TimeProvider.System);
        var expectedItemId = await db.RecommendationItems.Where(item => item.CandidateUserId == candidate.Id).Select(item => item.Id).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expectedItemId, Assert.Single((await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken)).Recommendations).ItemId);

        var lifecycle = await db.AccountLifecycles.SingleAsync(item => item.ApplicationUserId == candidate.Id, TestContext.Current.CancellationToken);
        lifecycle.DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Empty((await retrieval.GetCurrentAsync(viewer, TestContext.Current.CancellationToken)).Recommendations);
    }

    [Fact]
    public async Task WhenCandidateHasExistingUnseenSavedOrPassedItemsThenCandidateIsExcluded()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var unseen = await CreateUserAsync(scope.ServiceProvider);
        var saved = await CreateUserAsync(scope.ServiceProvider);
        var recentPass = await CreateUserAsync(scope.ServiceProvider);
        var oldPass = await CreateUserAsync(scope.ServiceProvider);
        var missingPassTime = await CreateUserAsync(scope.ServiceProvider);
        var candidates = new List<(ApplicationUser User, RecommendationDecision Decision, DateTimeOffset? DecidedAt)>
        {
            (unseen.User, RecommendationDecision.Unseen, null),
            (saved.User, RecommendationDecision.Saved, null),
            (recentPass.User, RecommendationDecision.Passed, DateTimeOffset.UtcNow.AddDays(-89)),
            (oldPass.User, RecommendationDecision.Passed, DateTimeOffset.UtcNow.AddDays(-91)),
            (missingPassTime.User, RecommendationDecision.Passed, null)
        };
        AddAnswer(db, viewer, question, "yes");
        foreach (var (candidate, _, _) in candidates)
            AddAnswer(db, candidate, question, "yes");

        var batch = new RecommendationBatch
        {
            Id = Guid.NewGuid(),
            ViewerUserId = viewer.Id,
            CreatedAt = DateTimeOffset.UtcNow,
            BatchDate = DateOnly.FromDateTime(DateTime.UtcNow)
        };
        foreach (var (candidate, decision, decidedAt) in candidates)
        {
            batch.Items.Add(new RecommendationItem
            {
                Id = Guid.NewGuid(),
                CandidateUserId = candidate.Id,
                SortOrder = batch.Items.Count,
                Decision = decision,
                DecidedAt = decidedAt,
                CompatibilityScore = 100m,
                EvidenceCoverage = 1m
            });
        }
        db.RecommendationBatches.Add(batch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateScreeningService(scope.ServiceProvider).ScreenAsync(viewer, TestContext.Current.CancellationToken);

        Assert.True(result.ViewerIsEligible);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task WhenViewerIsEligibleThenOnlyCompleteCandidatesMeetingThresholdAreReturnedInStableOrder()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (matchingCandidate, _) = await CreateUserAsync(scope.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000002"));
        var (matchingCandidateWithLowerId, _) = await CreateUserAsync(scope.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000001"));
        var (lowScoreCandidate, _) = await CreateUserAsync(scope.ServiceProvider);
        var (incompleteCandidate, _) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, matchingCandidate, question, "yes");
        AddAnswer(db, matchingCandidateWithLowerId, question, "yes");
        AddAnswer(db, lowScoreCandidate, question, "no");
        var lifecycle = await db.AccountLifecycles.SingleAsync(item => item.ApplicationUserId == viewer.Id, TestContext.Current.CancellationToken);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = CreateScreeningService(scope.ServiceProvider);

        var eligibleResult = await service.ScreenAsync(viewer, TestContext.Current.CancellationToken);

        Assert.True(eligibleResult.ViewerIsEligible);
        Assert.Equal([matchingCandidateWithLowerId.Id, matchingCandidate.Id], eligibleResult.Candidates.Select(candidate => candidate.CandidateUserId));
        Assert.All(eligibleResult.Candidates, candidate => Assert.Equal(100m, candidate.Score.Score));

        lifecycle.DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var ineligibleResult = await service.ScreenAsync(viewer, TestContext.Current.CancellationToken);

        Assert.False(ineligibleResult.ViewerIsEligible);
        Assert.Empty(ineligibleResult.Candidates);
    }

    [Fact]
    public async Task WhenIncomingInterestExistsThenItIsPrioritizedOverHigherScoresWithinBatchLimit()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (higherScore, _) = await CreateUserAsync(scope.ServiceProvider);
        var (interested, _) = await CreateUserAsync(scope.ServiceProvider);
        var (blocked, _) = await CreateUserAsync(scope.ServiceProvider);
        var secondQuestion = new Question
        {
            Id = Guid.NewGuid(), Code = "priority-test", CategoryId = question.CategoryId,
            Type = QuestionType.SingleChoice, ScoringWeight = 0.5m, UpdatedAt = question.UpdatedAt,
            Options = [new QuestionOption { Id = Guid.NewGuid(), OptionCode = "yes" }, new QuestionOption { Id = Guid.NewGuid(), OptionCode = "no", SortOrder = 1 }]
        };
        db.Questions.Add(secondQuestion);
        foreach (var user in new[] { viewer, higherScore, interested, blocked })
        {
            AddAnswer(db, user, question, "yes");
            AddAnswer(db, user, secondQuestion, user.Id == interested.Id ? "no" : "yes");
        }
        foreach (var sender in new[] { interested, blocked })
            db.ContactRequests.Add(new ContactRequest
            {
                Id = Guid.NewGuid(), SenderUserId = sender.Id, RecipientUserId = viewer.Id,
                SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
                State = ContactState.Pending, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = blocked.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var screening = await CreateScreeningService(scope.ServiceProvider, minimumScore: 30).ScreenAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { interested.Id, higherScore.Id }, screening.Candidates.Select(candidate => candidate.CandidateUserId));
        Assert.Equal(new decimal?[] { 50m, 100m }, screening.Candidates.Select(candidate => candidate.Score.Score));

        var result = await CreateBatchService(scope.ServiceProvider, 1, 1).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(BatchCreationStatus.Created, result);
        var item = await db.RecommendationItems.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(interested.Id, item.CandidateUserId);
        Assert.Equal(0, item.SortOrder);
    }

    [Fact]
    public async Task WhenCreatingBatchThenAllUnseenItemsCountTowardCapacityAndSavedItemsDoNot()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (validUnseen, _) = await CreateUserAsync(scope.ServiceProvider);
        var (blockedUnseen, _) = await CreateUserAsync(scope.ServiceProvider);
        var (saved, _) = await CreateUserAsync(scope.ServiceProvider);
        var (newCandidate, _) = await CreateUserAsync(scope.ServiceProvider);
        var (anotherCandidate, _) = await CreateUserAsync(scope.ServiceProvider);
        foreach (var user in new[] { viewer, validUnseen, blockedUnseen, saved, newCandidate, anotherCandidate })
            AddAnswer(db, user, question, "yes");
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = blockedUnseen.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow });
        var oldBatch = new RecommendationBatch
        {
            Id = Guid.NewGuid(), ViewerUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            BatchDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1))
        };
        oldBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = validUnseen.Id, SortOrder = 0, Decision = RecommendationDecision.Unseen });
        oldBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = blockedUnseen.Id, SortOrder = 1, Decision = RecommendationDecision.Unseen });
        oldBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = saved.Id, SortOrder = 2, Decision = RecommendationDecision.Saved });
        db.RecommendationBatches.Add(oldBatch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateBatchService(scope.ServiceProvider, 2, 3).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        Assert.Equal(BatchCreationStatus.Created, result);
        var batches = await db.RecommendationBatches.Include(batch => batch.Items).ThenInclude(item => item.ExplanationCategories)
            .OrderBy(batch => batch.BatchDate).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, batches.Count);
        Assert.Equal(new[] { validUnseen.Id, blockedUnseen.Id, saved.Id }.Order(), batches[0].Items.Select(item => item.CandidateUserId).Order());
        var added = Assert.Single(batches[1].Items);
        Assert.Equal((new[] { newCandidate.Id, anotherCandidate.Id }.Min(), 0, RecommendationDecision.Unseen, 100m, 1m),
            (added.CandidateUserId, added.SortOrder, added.Decision, added.CompatibilityScore, added.EvidenceCoverage));
        Assert.Equal(question.CategoryId, Assert.Single(added.ExplanationCategories).QuestionCategoryId);
    }

    [Fact]
    public async Task WhenConcurrentRunsCreateSameDayThenOnlyOneBatchIsStoredAndDailyLimitIsRespected()
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (first, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000001"));
        var (second, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000002"));
        var (third, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000003"));
        foreach (var user in new[] { viewer, first, second, third })
            AddAnswer(db, user, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var firstScope = services.CreateAsyncScope();
        await using var secondScope = services.CreateAsyncScope();

        var results = await Task.WhenAll(
            CreateBatchService(firstScope.ServiceProvider, 2, 3).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken),
            CreateBatchService(secondScope.ServiceProvider, 2, 3).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));

        Assert.Equal(new[] { BatchCreationStatus.Created, BatchCreationStatus.AlreadyExists }.Order(), results.Order());
        var batch = await db.RecommendationBatches.AsNoTracking().Include(item => item.Items)
            .SingleAsync(item => item.ViewerUserId == viewer.Id, TestContext.Current.CancellationToken);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), batch.BatchDate);
        Assert.Equal(new[] { first.Id, second.Id }, batch.Items.OrderBy(item => item.SortOrder).Select(item => item.CandidateUserId));
        Assert.Equal(new[] { 0, 1 }, batch.Items.OrderBy(item => item.SortOrder).Select(item => item.SortOrder));
    }

    [Fact]
    public async Task WhenNoCandidatesQualifyThenEmptyBatchIsStoredOnlyOnce()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = CreateBatchService(scope.ServiceProvider, 2, 2);

        var first = await service.CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken);
        var second = await service.CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken);

        Assert.Equal(BatchCreationStatus.Created, first);
        Assert.Equal(BatchCreationStatus.AlreadyExists, second);
        var batch = await db.RecommendationBatches.Include(item => item.Items).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Empty(batch.Items);
    }

    [Fact]
    public async Task WhenUnseenCapacityIsFullThenEmptyBatchIsStoredForEachUtcDay()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (unseen, _) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        foreach (var user in new[] { viewer, unseen, candidate })
            AddAnswer(db, user, question, "yes");
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 18, 23, 59, 59, TimeSpan.Zero));
        var oldBatch = new RecommendationBatch
        {
            Id = Guid.NewGuid(), ViewerUserId = viewer.Id, CreatedAt = clock.UtcNow.AddDays(-1),
            BatchDate = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime.AddDays(-1))
        };
        oldBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = unseen.Id, Decision = RecommendationDecision.Unseen });
        db.RecommendationBatches.Add(oldBatch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = CreateBatchService(scope.ServiceProvider, 1, 1, clock);

        Assert.Equal(BatchCreationStatus.Created, await service.CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        Assert.Equal(BatchCreationStatus.Created, await service.CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));

        var batches = await db.RecommendationBatches.AsNoTracking().Include(batch => batch.Items)
            .OrderBy(batch => batch.BatchDate).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, batches.Count);
        Assert.Equal(new DateOnly(2026, 11, 18), batches[1].BatchDate);
        Assert.Equal(new DateOnly(2026, 11, 19), batches[2].BatchDate);
        Assert.Empty(batches[1].Items);
        Assert.Empty(batches[2].Items);
        Assert.Equal(unseen.Id, Assert.Single(batches[0].Items).CandidateUserId);
    }

    [Fact]
    public async Task WhenViewerIsIneligibleThenExistingUnseenItemsAreRetainedAndNoBatchIsCreated()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _) = await CreateUserAsync(scope.ServiceProvider);
        var (candidate, _) = await CreateUserAsync(scope.ServiceProvider);
        var oldBatch = new RecommendationBatch
        {
            Id = Guid.NewGuid(), ViewerUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            BatchDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1))
        };
        oldBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = candidate.Id, Decision = RecommendationDecision.Unseen });
        db.RecommendationBatches.Add(oldBatch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateBatchService(scope.ServiceProvider, 2, 2).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken);

        Assert.Equal(BatchCreationStatus.ViewerIneligible, result);
        Assert.Equal(1, await db.RecommendationBatches.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await db.RecommendationItems.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenCandidatesChangeAfterScreeningThenTheyAreRecheckedBeforePersistence()
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (changed, _) = await CreateUserAsync(setup.ServiceProvider);
        var (blocked, _) = await CreateUserAsync(setup.ServiceProvider);
        var (passed, _) = await CreateUserAsync(setup.ServiceProvider);
        var (unchanged, _) = await CreateUserAsync(setup.ServiceProvider);
        foreach (var user in new[] { viewer, changed, blocked, passed, unchanged })
            AddAnswer(db, user, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var lockConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await lockConnection.OpenAsync(TestContext.Current.CancellationToken);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", lockConnection, lockTransaction);
        lockCommand.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await lockCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var generationScope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var generation = CreateBatchService(generationScope.ServiceProvider, 3, 3).CreateDailyBatchAsync(viewer, timeout.Token);

        await using var monitorConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitorConnection.OpenAsync(timeout.Token);
        await using var waitingCommand = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%')", monitorConnection);
        while (!(bool)(await waitingCommand.ExecuteScalarAsync(timeout.Token))!)
            await Task.Delay(50, timeout.Token);

        var changedAnswer = await db.UserAnswers.SingleAsync(answer => answer.ApplicationUserId == changed.Id, timeout.Token);
        changedAnswer.QuestionOptionId = question.Options.Single(option => option.OptionCode == "no").Id;
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = blocked.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow });
        var previousBatch = new RecommendationBatch
        {
            Id = Guid.NewGuid(), ViewerUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            BatchDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1))
        };
        previousBatch.Items.Add(new RecommendationItem
        {
            Id = Guid.NewGuid(), CandidateUserId = passed.Id, Decision = RecommendationDecision.Passed,
            DecidedAt = DateTimeOffset.UtcNow
        });
        db.RecommendationBatches.Add(previousBatch);
        await db.SaveChangesAsync(timeout.Token);
        await lockTransaction.CommitAsync(timeout.Token);

        Assert.Equal(BatchCreationStatus.Created, await generation);
        var batch = await db.RecommendationBatches.AsNoTracking().Include(item => item.Items)
            .SingleAsync(item => item.ViewerUserId == viewer.Id && item.Id != previousBatch.Id, timeout.Token);
        Assert.Equal(unchanged.Id, Assert.Single(batch.Items).CandidateUserId);
    }

    [Fact]
    public async Task WhenContactChangesAfterScreeningThenBatchRechecksAndReprioritizes()
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (expired, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000000"));
        var (excluded, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000001"));
        var (ordinary, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000002"));
        var (interested, _) = await CreateUserAsync(setup.ServiceProvider, Guid.Parse("90000000-0000-0000-0000-000000000003"));
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        foreach (var user in new[] { viewer, ordinary, excluded, interested, expired })
            AddAnswer(db, user, question, "yes");
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = expired.Id, RecipientUserId = viewer.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = ContactState.Pending, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = clock.UtcNow.AddSeconds(1)
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        lockCommand.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await lockCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var generationScope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var generation = CreateBatchService(generationScope.ServiceProvider, 2, 2, clock).CreateDailyBatchAsync(viewer, timeout.Token);
        await using var monitorConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitorConnection.OpenAsync(timeout.Token);
        await using var waitingCommand = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%')", monitorConnection);
        while (!(bool)(await waitingCommand.ExecuteScalarAsync(timeout.Token))!)
            await Task.Delay(50, timeout.Token);

        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        db.ContactRequests.AddRange(
            new ContactRequest { Id = Guid.NewGuid(), SenderUserId = interested.Id, RecipientUserId = viewer.Id, SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId, State = ContactState.Pending, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = clock.UtcNow.AddDays(1) },
            new ContactRequest { Id = Guid.NewGuid(), SenderUserId = viewer.Id, RecipientUserId = excluded.Id, SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId, State = ContactState.Pending, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = clock.UtcNow.AddDays(1) });
        await db.SaveChangesAsync(timeout.Token);
        await transaction.CommitAsync(timeout.Token);

        Assert.Equal(BatchCreationStatus.Created, await generation);
        var items = await db.RecommendationItems.AsNoTracking().OrderBy(item => item.SortOrder).ToListAsync(timeout.Token);
        Assert.Equal(new[] { interested.Id, ordinary.Id }, items.Select(item => item.CandidateUserId));
    }

    [Fact]
    public async Task WhenWorkerStartsThenItCreatesBatchesForEligibleViewersOnly()
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (eligibleViewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (ineligibleViewer, _) = await CreateUserAsync(setup.ServiceProvider);
        AddAnswer(db, eligibleViewer, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var worker = new RecommendationBatchWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new MatchingOptions { WorkerRetryIntervalMinutes = 1 }),
            TimeProvider.System,
            services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RecommendationBatchWorker>>());

        await worker.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, TestContext.Current.CancellationToken);
            while (!await db.RecommendationBatches.AsNoTracking()
                .AnyAsync(batch => batch.ViewerUserId == eligibleViewer.Id, cancellation.Token))
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellation.Token);

            Assert.Equal(0, await db.RecommendationBatches.AsNoTracking()
                .CountAsync(batch => batch.ViewerUserId == ineligibleViewer.Id, cancellation.Token));
            var batch = await db.RecommendationBatches.AsNoTracking().Include(item => item.Items)
                .SingleAsync(item => item.ViewerUserId == eligibleViewer.Id, cancellation.Token);
            Assert.Empty(batch.Items);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WhenWriteFailsThenNoPartialBatchIsStoredAndAnotherRunCanRetry()
    {
        using var services = await CreateServicesAsync();
        await using var setup = services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(setup.ServiceProvider);
        var (blocked, _) = await CreateUserAsync(setup.ServiceProvider);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, blocked, question, "yes");
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = blocked.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow });
        var oldBatch = new RecommendationBatch
        {
            Id = Guid.NewGuid(), ViewerUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            BatchDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1))
        };
        oldBatch.Items.Add(new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = blocked.Id, Decision = RecommendationDecision.Unseen });
        db.RecommendationBatches.Add(oldBatch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlRawAsync("CREATE FUNCTION reject_batch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test batch failure'; END; $$; CREATE TRIGGER reject_batch BEFORE INSERT ON \"RecommendationBatches\" FOR EACH ROW EXECUTE FUNCTION reject_batch();", TestContext.Current.CancellationToken);
        await using var failedScope = services.CreateAsyncScope();

        await Assert.ThrowsAsync<DbUpdateException>(() => CreateBatchService(failedScope.ServiceProvider, 2, 2)
            .CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken));

        Assert.Equal(1, await db.RecommendationItems.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await db.RecommendationBatches.CountAsync(TestContext.Current.CancellationToken));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_batch ON \"RecommendationBatches\"; DROP FUNCTION reject_batch();", TestContext.Current.CancellationToken);
        await using var retryScope = services.CreateAsyncScope();
        var retry = await CreateBatchService(retryScope.ServiceProvider, 2, 2).CreateDailyBatchAsync(viewer, TestContext.Current.CancellationToken);
        Assert.Equal(BatchCreationStatus.Created, retry);
        Assert.Equal(1, await db.RecommendationItems.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, await db.RecommendationBatches.CountAsync(TestContext.Current.CancellationToken));
    }

    private static RecommendationBatchService CreateBatchService(IServiceProvider services, int dailyLimit, int unseenLimit, TimeProvider? timeProvider = null)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var account = new AccountEligibilityService(db, services.GetRequiredService<UserManager<ApplicationUser>>(), Options.Create(new ContactOptions()));
        var eligibility = new MatchEligibilityService(db, account);
        var input = new ScoringInputService(db);
        var options = Options.Create(new MatchingOptions { NewRecommendationsPerUserPerDay = dailyLimit, MaxUnseenRecommendations = unseenLimit });
        var evaluator = new MatchEvaluationService(eligibility, input);
        var clock = timeProvider ?? TimeProvider.System;
        var screening = new CandidateScreeningService(db, account, evaluator, input, options, clock, NullLogger<CandidateScreeningService>.Instance);
        return new RecommendationBatchService(db, screening, account, eligibility, input, options, clock);
    }

    private async Task<ServiceProvider> CreateServicesAsync()
    {
        var databaseName = $"screening_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName, Pooling = false }.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(connectionString));
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<ApplicationDbContext>();
        services.AddSingleton<IOptions<ContactOptions>>(Options.Create(new ContactOptions()));
        services.AddSingleton<IOptions<MatchingOptions>>(Options.Create(new MatchingOptions()));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddScoped<AccountEligibilityService>();
        services.AddScoped<MatchEligibilityService>();
        services.AddScoped<ScoringInputService>();
        services.AddScoped<MatchEvaluationService>();
        services.AddScoped<CandidateScreeningService>();
        services.AddScoped<RecommendationBatchService>();
        var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    private static CandidateScreeningService CreateScreeningService(IServiceProvider services, TimeProvider? timeProvider = null, int minimumScore = 100)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var account = new AccountEligibilityService(db, services.GetRequiredService<UserManager<ApplicationUser>>(), Options.Create(new ContactOptions()));
        var evaluator = new MatchEvaluationService(new MatchEligibilityService(db, account), new ScoringInputService(db));
        return new CandidateScreeningService(
            db,
            account,
            evaluator,
            new ScoringInputService(db),
            Options.Create(new MatchingOptions { MinimumCompatibilityScore = minimumScore }),
            timeProvider ?? TimeProvider.System,
            NullLogger<CandidateScreeningService>.Instance);
    }

    private static async Task<(ApplicationUser User, Question Question)> CreateUserAsync(IServiceProvider services, Guid? userId = null)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"screening-{Guid.NewGuid():N}@example.edu";
        var user = new ApplicationUser { Id = userId ?? Guid.NewGuid(), UserName = email, Email = email, EmailConfirmed = true };
        Assert.True((await manager.CreateAsync(user, "Test-password1!")).Succeeded);
        var profile = new UserProfile
        {
            Id = Guid.NewGuid(), ApplicationUserId = user.Id, DisplayName = "Member",
            StudyDomainId = Guid.Parse("10000000-0000-0000-0000-000000000011"), SchoolId = Guid.Parse("20000000-0000-0000-0000-000000000002"),
            LanguageId = Guid.Parse("70000000-0000-0000-0000-000000000001"), EthnicityId = Guid.Parse("40000000-0000-0000-0000-000000000001")
        };
        db.UserProfiles.Add(profile);
        db.UserProfileIntentions.Add(new UserProfileIntention { UserProfileId = profile.Id, UserIntentionId = FriendshipIntentId });
        db.UserProfileImages.Add(new UserProfileImage { Id = Guid.NewGuid(), UserProfileId = profile.Id, ImageKey = $"screening/{user.Id:N}.webp", IsAvatar = true });
        db.AccountLifecycles.Add(new AccountLifecycle { ApplicationUserId = user.Id, Status = AccountStatus.Active, DiscoverabilityOptIn = true });
        var question = await db.Questions.AsNoTracking().Include(item => item.Options)
            .SingleOrDefaultAsync(item => item.Code == "candidate-screening", TestContext.Current.CancellationToken);
        if (question is null)
        {
            question = new Question
            {
                Id = Guid.NewGuid(), Code = "candidate-screening", CategoryId = Guid.Parse("80000000-0000-0000-0000-000000000001"),
                Type = QuestionType.SingleChoice, ScoringWeight = 0.5m, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                Options =
                [
                    new QuestionOption { Id = Guid.NewGuid(), OptionCode = "yes", SortOrder = 0 },
                    new QuestionOption { Id = Guid.NewGuid(), OptionCode = "no", SortOrder = 1 }
                ]
            };
            db.Questions.Add(question);
        }
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (user, question);
    }

    private static async Task AddInboundRequestsAsync(ApplicationDbContext db, Guid recipientId, int count, DateTimeOffset now)
    {
        for (var index = 0; index < count; index++)
        {
            var senderId = Guid.NewGuid();
            db.Users.Add(new ApplicationUser { Id = senderId, UserName = $"sender-{senderId:N}" });
            db.ContactRequests.Add(new ContactRequest
            {
                Id = Guid.NewGuid(), SenderUserId = senderId, RecipientUserId = recipientId,
                SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
                State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(1)
            });
        }
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static void AddAnswer(ApplicationDbContext db, ApplicationUser user, Question question, string optionCode)
    {
        var option = question.Options.Single(item => item.OptionCode == optionCode);
        db.UserAnswers.Add(new UserAnswer
        {
            Id = Guid.NewGuid(),
            ApplicationUserId = user.Id,
            QuestionId = question.Id,
            QuestionOptionId = option.Id,
            UpdatedAt = question.UpdatedAt
        });
    }

    [Fact]
    public async Task WhenClearingUnavailableSavedOnlyUnsafeOwnedItemsArePermanentlyPassed()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, batch, hidden) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        var question = await db.Questions.AsNoTracking().Include(current => current.Options).SingleAsync(current => current.Code == "candidate-screening", TestContext.Current.CancellationToken);
        var safe = await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Saved);
        var (other, otherCandidate, _, otherItem) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = candidate.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow });
        db.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerUserId = otherCandidate.Id, BlockedUserId = other.Id, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);
        using var withoutToken = await CreateDecisionClientAsync(factory, viewer.Id, includeAntiforgery: false);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using var unauthorized = await anonymous.PostAsync("/api/recommendations/clear-unavailable-saved", null, TestContext.Current.CancellationToken);
        using var invalid = await withoutToken.PostAsync("/api/recommendations/clear-unavailable-saved", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var cleared = await client.PostAsync("/api/recommendations/clear-unavailable-saved", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        Assert.Equal(string.Empty, await cleared.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var items = await db.RecommendationItems.AsNoTracking().Where(item => item.Id == hidden.Id || item.Id == safe.Id || item.Id == otherItem.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Passed, items.Single(item => item.Id == hidden.Id).Decision);
        Assert.NotEqual(hidden.DecidedAt, items.Single(item => item.Id == hidden.Id).DecidedAt);
        Assert.Equal(RecommendationDecision.Saved, items.Single(item => item.Id == safe.Id).Decision);
        Assert.Equal(RecommendationDecision.Saved, items.Single(item => item.Id == otherItem.Id).Decision);
        Assert.NotEqual(viewer.Id, other.Id);
        using var retry = await client.PostAsync("/api/recommendations/clear-unavailable-saved", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
        Assert.Equal(items.Single(item => item.Id == hidden.Id).DecidedAt,
            (await db.RecommendationItems.AsNoTracking().SingleAsync(item => item.Id == hidden.Id, TestContext.Current.CancellationToken)).DecidedAt);
    }

    [Fact]
    public async Task WhenSavedCleanupWaitsForViewerLockItUsesCurrentPairSafety()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        var block = new UserBlock { Id = Guid.NewGuid(), BlockerUserId = candidate.Id, BlockedUserId = viewer.Id, CreatedAt = DateTimeOffset.UtcNow };
        db.UserBlocks.Add(block);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(timeout.Token);
        await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await command.ExecuteNonQueryAsync(timeout.Token);
        var pending = client.PostAsync("/api/recommendations/clear-unavailable-saved", null, timeout.Token);
        await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitor.OpenAsync(timeout.Token);
        await using var waiting = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%')", monitor);
        while (!(bool)(await waiting.ExecuteScalarAsync(timeout.Token))!)
            await Task.Delay(50, timeout.Token);
        db.UserBlocks.Remove(block);
        await db.SaveChangesAsync(timeout.Token);
        await transaction.CommitAsync(timeout.Token);

        using var response = await pending;
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var retained = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, timeout.Token);
        Assert.Equal(RecommendationDecision.Saved, retained.Decision);
        Assert.Equal(item.DecidedAt, retained.DecidedAt);
    }

    [Fact]
    public async Task WhenViewerIsUnavailableClearingSavedItemsDoesNotChangeThem()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        (await db.AccountLifecycles.SingleAsync(lifecycle => lifecycle.ApplicationUserId == viewer.Id, TestContext.Current.CancellationToken)).DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var result = await client.PostAsync("/api/recommendations/clear-unavailable-saved", null, TestContext.Current.CancellationToken);
        await AssertDecisionProblemAsync(result, "unavailable");
        Assert.Equal(RecommendationDecision.Saved, (await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken)).Decision);
    }

    [Theory]
    [InlineData(RecommendationDecision.Unseen, "save", "Saved")]
    [InlineData(RecommendationDecision.Unseen, "pass", "Passed")]
    [InlineData(RecommendationDecision.Saved, "pass", "Passed")]
    [InlineData(RecommendationDecision.Unseen, "interest", "Interested")]
    [InlineData(RecommendationDecision.Saved, "interest", "Interested")]
    public async Task WhenRecommendationIsDecidedThenRetryPreservesTheOriginalDecisionTime(
        RecommendationDecision initial, string action, string expected)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, initial);
        var previousTime = item.DecidedAt;
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var first = await PostDecisionAsync(client, item.Id, action);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var result = await first.Content.ReadFromJsonAsync<RecommendationDecisionResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(item.Id, result.ItemId);
        Assert.Equal(expected, result.Decision);
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(Enum.Parse<RecommendationDecision>(expected), persisted.Decision);
        Assert.NotNull(persisted.DecidedAt);
        Assert.NotEqual(previousTime, persisted.DecidedAt);

        using var retry = await PostDecisionAsync(client, item.Id, action);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var repeated = await retry.Content.ReadFromJsonAsync<RecommendationDecisionResponse>(TestContext.Current.CancellationToken);
        Assert.Equal(result, repeated);
        var afterRetry = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(persisted.Decision, afterRetry.Decision);
        Assert.Equal(persisted.DecidedAt, afterRetry.DecidedAt);
    }

    [Theory]
    [InlineData(RecommendationDecision.Passed, "save")]
    [InlineData(RecommendationDecision.Passed, "interest")]
    [InlineData(RecommendationDecision.Interested, "save")]
    [InlineData(RecommendationDecision.Interested, "pass")]
    public async Task WhenRecommendationHasAFinalDecisionThenConflictingDecisionIsRejected(RecommendationDecision initial, string action)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, initial);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, action);
        await AssertDecisionProblemAsync(response, "already_decided");
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(initial, persisted.Decision);
        Assert.Equal(item.DecidedAt, persisted.DecidedAt);
    }

    [Theory]
    [InlineData("viewer-block", "save")]
    [InlineData("candidate-block", "pass")]
    [InlineData("viewer-opt-out", "save")]
    [InlineData("candidate-opt-out", "pass")]
    [InlineData("outgoing-contact", "save")]
    [InlineData("incoming-expired", "pass")]
    [InlineData("viewer-block", "interest")]
    [InlineData("candidate-opt-out", "interest")]
    [InlineData("outgoing-contact", "interest")]
    [InlineData("incoming-expired", "interest")]
    public async Task WhenPairBecomesUnsafeThenDecisionIsUnavailableAndItemIsPreserved(string restriction, string action)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var now = DateTimeOffset.UtcNow;
        if (restriction.EndsWith("-block", StringComparison.Ordinal))
            db.UserBlocks.Add(new UserBlock
            {
                Id = Guid.NewGuid(), BlockerUserId = restriction == "viewer-block" ? viewer.Id : candidate.Id,
                BlockedUserId = restriction == "viewer-block" ? candidate.Id : viewer.Id, CreatedAt = now
            });
        else if (restriction.EndsWith("-opt-out", StringComparison.Ordinal))
        {
            var userId = restriction == "viewer-opt-out" ? viewer.Id : candidate.Id;
            (await db.AccountLifecycles.SingleAsync(lifecycle => lifecycle.ApplicationUserId == userId, TestContext.Current.CancellationToken)).DiscoverabilityOptIn = false;
        }
        else
            db.ContactRequests.Add(new ContactRequest
            {
                Id = Guid.NewGuid(), SenderUserId = restriction == "outgoing-contact" ? viewer.Id : candidate.Id,
                RecipientUserId = restriction == "outgoing-contact" ? candidate.Id : viewer.Id,
                SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
                State = ContactState.Pending, CreatedAt = now.AddDays(-1), ExpiresAt = now.AddHours(-1)
            });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, action);
        await AssertDecisionProblemAsync(response, "unavailable");
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Unseen, persisted.Decision);
        Assert.Null(persisted.DecidedAt);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("pass")]
    [InlineData("interest")]
    public async Task WhenDecisionRouteIsCalledThenAuthenticationAntiforgeryAndOwnershipAreEnforced(string action)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var (other, _) = await CreateUserAsync(scope.ServiceProvider);
        await using var factory = CreateDecisionFactory(db);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using var withoutToken = await CreateDecisionClientAsync(factory, viewer.Id, includeAntiforgery: false);
        using var otherClient = await CreateDecisionClientAsync(factory, other.Id);
        using var owner = await CreateDecisionClientAsync(factory, viewer.Id);
        var anonymousToken = await anonymous.GetFromJsonAsync<AntiforgeryResponse>("/api/auth/antiforgery", TestContext.Current.CancellationToken);
        Assert.NotNull(anonymousToken);
        anonymous.DefaultRequestHeaders.Add("RequestVerificationToken", anonymousToken.Token);

        using var unauthenticated = await PostDecisionAsync(anonymous, item.Id, action);
        using var unprotected = await PostDecisionAsync(withoutToken, item.Id, action);
        using var wrongOwner = await PostDecisionAsync(otherClient, item.Id, action);
        using var missing = await PostDecisionAsync(owner, Guid.NewGuid(), action);
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, unprotected.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(RecommendationDecision.Unseen, persisted.Decision);
        Assert.Null(persisted.DecidedAt);
        var body = (await unauthenticated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Split("HEADERS", StringSplitOptions.None)[0];
        Assert.True(unauthenticated.StatusCode == HttpStatusCode.Unauthorized,
            $"Expected 401, received {(int)unauthenticated.StatusCode} ({unauthenticated.StatusCode}); body: {body}");
    }

    [Fact]
    public async Task WhenSavedLimitIsReachedThenRetrySucceedsAndPassingFreesCapacityIncludingHistoricalItems()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, batch, firstSaved) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        var question = await db.Questions.AsNoTracking().Include(current => current.Options).SingleAsync(current => current.Code == "candidate-screening", TestContext.Current.CancellationToken);
        for (var index = 0; index < 8; index++)
            await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Saved);
        var unseen = await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Unseen);
        await AddInboundRequestsAsync(db, viewer.Id, 5, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var before = await client.GetAsync("/api/recommendations/current", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using var json = JsonDocument.Parse(await before.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var cards = json.RootElement.GetProperty("recommendations").EnumerateArray().ToArray();
        Assert.Equal(10, cards.Length);
        var savedCard = cards.Single(card => card.GetProperty("itemId").GetGuid() == firstSaved.Id);
        var unseenCard = cards.Single(card => card.GetProperty("itemId").GetGuid() == unseen.Id);
        Assert.True(savedCard.GetProperty("isSaved").GetBoolean());
        Assert.False(unseenCard.GetProperty("isSaved").GetBoolean());
        Assert.Equal(new[] { "categoryNames", "coverage", "displayName", "hasIncomingInterest", "isSaved", "itemId", "matchLabel", "schoolName" },
            savedCard.EnumerateObject().Select(property => property.Name).Order().ToArray());

        using var rejected = await PostDecisionAsync(client, unseen.Id, "save");
        await AssertDecisionProblemAsync(rejected, "saved_limit_reached");
        using var retry = await PostDecisionAsync(client, firstSaved.Id, "save");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var unchanged = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == firstSaved.Id, TestContext.Current.CancellationToken);
        Assert.Equal(firstSaved.DecidedAt, unchanged.DecidedAt);
        using var passed = await PostDecisionAsync(client, firstSaved.Id, "pass");
        Assert.Equal(HttpStatusCode.OK, passed.StatusCode);
        using var saved = await PostDecisionAsync(client, unseen.Id, "save");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(9, await db.RecommendationItems.AsNoTracking().CountAsync(current => current.RecommendationBatch.ViewerUserId == viewer.Id && current.Decision == RecommendationDecision.Saved, TestContext.Current.CancellationToken));
        Assert.Equal(RecommendationDecision.Passed, (await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == firstSaved.Id, TestContext.Current.CancellationToken)).Decision);
    }

    [Fact]
    public async Task WhenConcurrentSavesCompeteForLastSlotThenExactlyOneIsSaved()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, batch, _) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        var question = await db.Questions.AsNoTracking().Include(current => current.Options).SingleAsync(current => current.Code == "candidate-screening", TestContext.Current.CancellationToken);
        for (var index = 0; index < 7; index++)
            await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Saved);
        var first = await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Unseen);
        var second = await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Unseen);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        var responses = await Task.WhenAll(PostDecisionAsync(client, first.Id, "save"), PostDecisionAsync(client, second.Id, "save"));
        try
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            await AssertDecisionProblemAsync(rejected, "saved_limit_reached");
            var decisions = await db.RecommendationItems.AsNoTracking().Where(current => current.Id == first.Id || current.Id == second.Id)
                .Select(current => new { current.Decision, current.DecidedAt }).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Single(decisions, current => current.Decision == RecommendationDecision.Saved && current.DecidedAt != null);
            Assert.Single(decisions, current => current.Decision == RecommendationDecision.Unseen && current.DecidedAt == null);
            Assert.Equal(9, await db.RecommendationItems.AsNoTracking().CountAsync(current => current.RecommendationBatch.ViewerUserId == viewer.Id && current.Decision == RecommendationDecision.Saved, TestContext.Current.CancellationToken));
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    [Fact]
    public async Task WhenDecisionRateLimitIsReachedThenAnotherAuthenticatedUserHasAnIndependentPartition()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, _) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var (other, _) = await CreateUserAsync(scope.ServiceProvider);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);
        using var otherClient = await CreateDecisionClientAsync(factory, other.Id);
        var missing = Guid.NewGuid();

        for (var index = 0; index < 30; index++)
        {
            using var response = await PostDecisionAsync(client, missing, index % 2 == 0 ? "save" : "pass");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var limited = await PostDecisionAsync(client, missing, "pass");
        using var independent = await PostDecisionAsync(otherClient, missing, "save");
        Assert.Equal(HttpStatusCode.NotFound, independent.StatusCode);
        var limitedBody = (await limited.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Split("HEADERS", StringSplitOptions.None)[0];
        Assert.True(limited.StatusCode == HttpStatusCode.TooManyRequests,
            $"Expected 429, received {(int)limited.StatusCode} ({limited.StatusCode}); body: {limitedBody}");
    }

    private static async Task<(ApplicationUser Viewer, ApplicationUser Candidate, RecommendationBatch Batch, RecommendationItem Item)> CreateDecisionItemAsync(
        IServiceProvider services, RecommendationDecision decision)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(services);
        var (candidate, _) = await CreateUserAsync(services);
        AddAnswer(db, viewer, question, "yes");
        AddAnswer(db, candidate, question, "yes");
        var now = DateTimeOffset.UtcNow.AddDays(-2);
        var batch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime), CreatedAt = now };
        var item = new RecommendationItem
        {
            Id = Guid.NewGuid(), CandidateUserId = candidate.Id, Decision = decision,
            DecidedAt = decision == RecommendationDecision.Unseen ? null : new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            CompatibilityScore = 80m, EvidenceCoverage = 1m
        };
        batch.Items.Add(item);
        db.RecommendationBatches.Add(batch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (viewer, candidate, batch, item);
    }

    private static async Task<RecommendationItem> AddDecisionCandidateAsync(IServiceProvider services, RecommendationBatch batch, Question question, RecommendationDecision decision)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var (candidate, _) = await CreateUserAsync(services);
        AddAnswer(db, candidate, question, "yes");
        var item = new RecommendationItem
        {
            Id = Guid.NewGuid(), CandidateUserId = candidate.Id, SortOrder = batch.Items.Count,
            Decision = decision, DecidedAt = decision == RecommendationDecision.Unseen ? null : new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };
        batch.Items.Add(item);
        db.RecommendationItems.Add(item);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return item;
    }

    private static WebApplicationFactory<Program> CreateDecisionFactory(ApplicationDbContext db, bool enableInterest = true, int expiryDays = 7) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", db.Database.GetConnectionString());
            builder.UseSetting("Matching:StartRecommendationWorkerAtLaunch", "false");
            builder.UseSetting("Matching:EnableRecommendationInterest", enableInterest.ToString());
            builder.UseSetting("Contact:PendingExpiryDays", expiryDays.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });

    private static async Task<HttpClient> CreateDecisionClientAsync(WebApplicationFactory<Program> factory, Guid userId, bool includeAntiforgery = true)
    {
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var now = DateTimeOffset.UtcNow;
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], IdentityConstants.ApplicationScheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now.AddHours(1) }, IdentityConstants.ApplicationScheme);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}");
        if (includeAntiforgery)
        {
            var token = await client.GetFromJsonAsync<AntiforgeryResponse>("/api/auth/antiforgery", TestContext.Current.CancellationToken);
            Assert.NotNull(token);
            Assert.False(string.IsNullOrEmpty(token.Token));
            client.DefaultRequestHeaders.Add("RequestVerificationToken", token.Token);
        }
        return client;
    }

    private static Task<HttpResponseMessage> PostDecisionAsync(HttpClient client, Guid itemId, string action) =>
        client.PostAsync($"/api/recommendations/{itemId:D}/{action}", null, TestContext.Current.CancellationToken);

    private static async Task AssertDecisionProblemAsync(HttpResponseMessage response, string title)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(title, json.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task WhenHistoricalItemIsInterestedThenScreeningExcludesItsCandidate()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, interested, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Interested);
        var (eligible, question) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, eligible, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateScreeningService(scope.ServiceProvider).ScreenAsync(viewer, TestContext.Current.CancellationToken);

        Assert.True(result.ViewerIsEligible);
        Assert.Equal(eligible.Id, Assert.Single(result.Candidates).CandidateUserId);
        Assert.DoesNotContain(result.Candidates, candidate => candidate.CandidateUserId == interested.Id);
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Interested, persisted.Decision);
        Assert.Equal(item.DecidedAt, persisted.DecidedAt);
    }

    [Fact]
    public async Task WhenInterestedItemIsAddedAfterScreeningThenBatchRechecksItUnderViewerLock()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, question) = await CreateUserAsync(scope.ServiceProvider);
        var (interested, _) = await CreateUserAsync(scope.ServiceProvider);
        var (eligible, _) = await CreateUserAsync(scope.ServiceProvider);
        foreach (var user in new[] { viewer, interested, eligible })
            AddAnswer(db, user, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(timeout.Token);
        await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await command.ExecuteNonQueryAsync(timeout.Token);
        await using var generationScope = services.CreateAsyncScope();
        var generation = CreateBatchService(generationScope.ServiceProvider, 2, 2).CreateDailyBatchAsync(viewer, timeout.Token);
        await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitor.OpenAsync(timeout.Token);
        await using var waiting = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%')", monitor);
        while (!(bool)(await waiting.ExecuteScalarAsync(timeout.Token))!)
            await Task.Delay(50, timeout.Token);

        var now = DateTimeOffset.UtcNow;
        var previous = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = viewer.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime.AddDays(-1)), CreatedAt = now.AddDays(-1) };
        var item = new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = interested.Id, Decision = RecommendationDecision.Interested, DecidedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        previous.Items.Add(item);
        db.RecommendationBatches.Add(previous);
        await db.SaveChangesAsync(timeout.Token);
        await transaction.CommitAsync(timeout.Token);

        Assert.Equal(BatchCreationStatus.Created, await generation);
        var created = await db.RecommendationBatches.AsNoTracking().Include(current => current.Items)
            .SingleAsync(current => current.ViewerUserId == viewer.Id && current.Id != previous.Id, timeout.Token);
        Assert.Equal(eligible.Id, Assert.Single(created.Items).CandidateUserId);
        var retained = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, timeout.Token);
        Assert.Equal(RecommendationDecision.Interested, retained.Decision);
        Assert.Equal(item.DecidedAt, retained.DecidedAt);
    }

    [Fact]
    public async Task WhenPassAndBatchCreationCompeteThenTheyRespectTheUnseenLimit()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, previous, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var (eligible, question) = await CreateUserAsync(scope.ServiceProvider);
        AddAnswer(db, eligible, question, "yes");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(timeout.Token);
        await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", $"MeetCampus:recommendations:{viewer.Id:D}");
        await command.ExecuteNonQueryAsync(timeout.Token);
        await using var generationScope = services.CreateAsyncScope();
        var decision = PostDecisionAsync(client, item.Id, "pass");
        var generation = CreateBatchService(generationScope.ServiceProvider, 1, 1).CreateDailyBatchAsync(viewer, timeout.Token);
        await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString());
        await monitor.OpenAsync(timeout.Token);
        await using var waiting = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory' AND query LIKE '%pg_advisory_xact_lock%'", monitor);
        while ((long)(await waiting.ExecuteScalarAsync(timeout.Token))! < 2)
            await Task.Delay(50, timeout.Token);
        await transaction.CommitAsync(timeout.Token);

        using var response = await decision;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(BatchCreationStatus.Created, await generation);
        var passed = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, timeout.Token);
        Assert.Equal(RecommendationDecision.Passed, passed.Decision);
        var currentBatch = await db.RecommendationBatches.AsNoTracking().Include(current => current.Items)
            .SingleAsync(current => current.ViewerUserId == viewer.Id && current.Id != previous.Id, timeout.Token);
        Assert.All(currentBatch.Items, current => Assert.Equal(eligible.Id, current.CandidateUserId));
        Assert.True(await db.RecommendationItems.AsNoTracking().CountAsync(current =>
            current.RecommendationBatch.ViewerUserId == viewer.Id && current.Decision == RecommendationDecision.Unseen, timeout.Token) <= 1);
    }

    [Fact]
    public async Task WhenSaveAndPassRaceOnTheSameItemThenTheFinalDecisionIsPassed()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        var responses = await Task.WhenAll(PostDecisionAsync(client, item.Id, "save"), PostDecisionAsync(client, item.Id, "pass"));
        using var save = responses[0];
        using var pass = responses[1];
        Assert.Equal(HttpStatusCode.OK, pass.StatusCode);
        if (save.StatusCode == HttpStatusCode.Conflict)
            await AssertDecisionProblemAsync(save, "already_decided");
        else
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Passed, persisted.Decision);
        Assert.NotNull(persisted.DecidedAt);
    }

    [Fact]
    public async Task WhenIncomingInterestIsActiveThenSavingRemainsAllowedAndCardReflectsBothStates()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var now = DateTimeOffset.UtcNow;
        db.ContactRequests.Add(new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = candidate.Id, RecipientUserId = viewer.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(1)
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, "save");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var current = await client.GetAsync("/api/recommendations/current", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        var payload = await current.Content.ReadFromJsonAsync<RecommendationListResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(payload);
        var card = Assert.Single(payload.Recommendations);
        Assert.Equal(item.Id, card.ItemId);
        Assert.True(card.IsSaved);
        Assert.True(card.HasIncomingInterest);
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(currentItem => currentItem.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Saved, persisted.Decision);
    }
}