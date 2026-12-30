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

public sealed class CandidateScreeningServiceTests(PostgreSqlContainerFixture fixture) : IClassFixture<PostgreSqlContainerFixture>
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
        Assert.Equal(new[] { "categoryNames", "coverage", "hasIncomingInterest", "itemId", "matchLabel", "schoolName" }, root.GetProperty("recommendations")[0].EnumerateObject().Select(property => property.Name).Order().ToArray());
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
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName }.ConnectionString;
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
            Id = Guid.NewGuid(), ApplicationUserId = user.Id,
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
}