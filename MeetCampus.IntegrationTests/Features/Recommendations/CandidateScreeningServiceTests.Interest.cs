using System.Net;
using MeetCampus.Data;
using MeetCampus.Data.Contact;
using MeetCampus.Data.Matching;
using MeetCampus.Data.Profiles;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Recommendations.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MeetCampus.Configuration;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed partial class CandidateScreeningServiceTests
{
    [Fact]
    public async Task WhenInterestIsDisabledThenTheEndpointDoesNotRecordADecision()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        await using var factory = CreateDecisionFactory(db, enableInterest: false);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, "interest");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(await db.ContactRequests.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Unseen, persisted.Decision);
        Assert.Null(persisted.DecidedAt);
    }

    [Fact]
    public async Task WhenInterestIsRepeatedThenOneRequestUsesTheHighestPrioritySharedIntent()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Saved);
        var studyId = await db.UserIntentions.Where(intent => intent.Code == "study-partner")
            .Select(intent => intent.Id).SingleAsync(TestContext.Current.CancellationToken);
        var profiles = await db.UserProfiles.Where(profile => profile.ApplicationUserId == viewer.Id || profile.ApplicationUserId == candidate.Id)
            .Select(profile => profile.Id).ToListAsync(TestContext.Current.CancellationToken);
        foreach (var profileId in profiles)
            db.UserProfileIntentions.Add(new UserProfileIntention { UserProfileId = profileId, UserIntentionId = studyId });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db, expiryDays: 2);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        var responses = await Task.WhenAll(PostDecisionAsync(client, item.Id, "interest"), PostDecisionAsync(client, item.Id, "interest"));
        foreach (var response in responses)
        {
            using (response) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        var request = await db.ContactRequests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        var saved = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal((viewer.Id, candidate.Id), (request.SenderUserId, request.RecipientUserId));
        Assert.Equal((studyId, studyId), (request.SenderIntentId, request.RecipientIntentId));
        Assert.Equal(ContactState.Pending, request.State);
        Assert.Equal(request.CreatedAt.AddDays(2), request.ExpiresAt);
        Assert.Equal(RecommendationDecision.Interested, saved.Decision);
        Assert.Equal(request.CreatedAt, saved.DecidedAt);
        Assert.Null(request.ConversationId);
    }

    [Fact]
    public async Task WhenCreatingTheRequestFailsThenTheDecisionIsRolledBack()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE \"ContactRequests\" ADD CONSTRAINT test_reject_same_intents CHECK (\"SenderIntentId\" <> \"RecipientIntentId\")",
            TestContext.Current.CancellationToken);
        var service = new RecommendationDecisionService(db,
            scope.ServiceProvider.GetRequiredService<MatchEligibilityService>(),
            scope.ServiceProvider.GetRequiredService<AccountEligibilityService>(),
            Options.Create(new MatchingOptions()), Options.Create(new ContactOptions()), TimeProvider.System);

        await Assert.ThrowsAsync<DbUpdateException>(() => service.DecideAsync(viewer.Id, item.Id,
            RecommendationDecision.Interested, TestContext.Current.CancellationToken));
        var persisted = await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken);
        Assert.Equal(RecommendationDecision.Unseen, persisted.Decision);
        Assert.Null(persisted.DecidedAt);
        Assert.Empty(await db.ContactRequests.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenBothMembersShowInterestTogetherThenOnlyOnePendingRequestIsCreated()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var now = DateTimeOffset.UtcNow;
        var reverseBatch = new RecommendationBatch { Id = Guid.NewGuid(), ViewerUserId = candidate.Id, BatchDate = DateOnly.FromDateTime(now.UtcDateTime), CreatedAt = now };
        var reverse = new RecommendationItem { Id = Guid.NewGuid(), CandidateUserId = viewer.Id, Decision = RecommendationDecision.Unseen };
        reverseBatch.Items.Add(reverse);
        db.RecommendationBatches.Add(reverseBatch);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var first = await CreateDecisionClientAsync(factory, viewer.Id);
        using var second = await CreateDecisionClientAsync(factory, candidate.Id);

        var responses = await Task.WhenAll(PostDecisionAsync(first, item.Id, "interest"), PostDecisionAsync(second, reverse.Id, "interest"));
        foreach (var response in responses)
        {
            using (response) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        var request = await db.ContactRequests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ContactState.Pending, request.State);
        Assert.Null(request.ConversationId);
        Assert.Equal(2, await db.RecommendationItems.AsNoTracking().CountAsync(current =>
            (current.Id == item.Id || current.Id == reverse.Id) && current.Decision == RecommendationDecision.Interested,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, await db.Conversations.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenInterestsCompeteForTheLastOutboundSlotThenOnlyOneRequestIsCreated()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, _, batch, firstItem) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        var question = await db.Questions.AsNoTracking().Include(current => current.Options)
            .SingleAsync(current => current.Code == "candidate-screening", TestContext.Current.CancellationToken);
        var secondItem = await AddDecisionCandidateAsync(scope.ServiceProvider, batch, question, RecommendationDecision.Unseen);
        await AddOutboundRequestsAsync(db, viewer.Id, 2);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        var responses = await Task.WhenAll(PostDecisionAsync(client, firstItem.Id, "interest"), PostDecisionAsync(client, secondItem.Id, "interest"));
        try
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            await AssertDecisionProblemAsync(Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict), "pending_limit_reached");
            Assert.Equal(3, await db.ContactRequests.AsNoTracking().CountAsync(request => request.SenderUserId == viewer.Id, TestContext.Current.CancellationToken));
            var decisions = await db.RecommendationItems.AsNoTracking().Where(current => current.Id == firstItem.Id || current.Id == secondItem.Id)
                .Select(current => current.Decision).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Single(decisions, decision => decision == RecommendationDecision.Interested);
            Assert.Single(decisions, decision => decision == RecommendationDecision.Unseen);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task WhenIncomingInterestExistsAtOutboundLimitThenItDoesNotCreateAnotherRequest()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        await AddOutboundRequestsAsync(db, viewer.Id, 3);
        var now = DateTimeOffset.UtcNow;
        var incoming = new ContactRequest
        {
            Id = Guid.NewGuid(), SenderUserId = candidate.Id, RecipientUserId = viewer.Id,
            SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
            State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(1)
        };
        db.ContactRequests.Add(incoming);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, "interest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, await db.ContactRequests.AsNoTracking().CountAsync(request => request.SenderUserId == viewer.Id, TestContext.Current.CancellationToken));
        var persisted = await db.ContactRequests.AsNoTracking().SingleAsync(request => request.Id == incoming.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ContactState.Pending, persisted.State);
        Assert.Null(persisted.ConversationId);
        Assert.Equal(RecommendationDecision.Interested, (await db.RecommendationItems.AsNoTracking().SingleAsync(current => current.Id == item.Id, TestContext.Current.CancellationToken)).Decision);
    }

    [Fact]
    public async Task WhenRecipientIsAtIncomingThresholdThenInterestCanStillBeCreated()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        await AddInboundRequestsAsync(db, candidate.Id, 5, DateTimeOffset.UtcNow);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, "interest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await db.ContactRequests.AsNoTracking().AnyAsync(request => request.SenderUserId == viewer.Id && request.RecipientUserId == candidate.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenOutboundRequestsAreExpiredOrMissingExpiryThenTheyDoNotUsePendingCapacity()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (viewer, candidate, _, item) = await CreateDecisionItemAsync(scope.ServiceProvider, RecommendationDecision.Unseen);
        await AddOutboundRequestsAsync(db, viewer.Id, 3);
        var existing = await db.ContactRequests.Where(request => request.SenderUserId == viewer.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        existing[0].ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        existing[1].ExpiresAt = null;
        existing[2].State = ContactState.Cancelled;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using var factory = CreateDecisionFactory(db);
        using var client = await CreateDecisionClientAsync(factory, viewer.Id);

        using var response = await PostDecisionAsync(client, item.Id, "interest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await db.ContactRequests.AsNoTracking().AnyAsync(request => request.SenderUserId == viewer.Id && request.RecipientUserId == candidate.Id, TestContext.Current.CancellationToken));
    }

    private static async Task AddOutboundRequestsAsync(ApplicationDbContext db, Guid senderId, int count)
    {
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < count; index++)
        {
            var recipientId = Guid.NewGuid();
            db.Users.Add(new MeetCampus.Data.User.ApplicationUser { Id = recipientId, UserName = $"recipient-{recipientId:N}" });
            db.ContactRequests.Add(new ContactRequest
            {
                Id = Guid.NewGuid(), SenderUserId = senderId, RecipientUserId = recipientId,
                SenderIntentId = FriendshipIntentId, RecipientIntentId = FriendshipIntentId,
                State = ContactState.Pending, CreatedAt = now, ExpiresAt = now.AddDays(1)
            });
        }
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
