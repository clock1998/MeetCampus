using MeetCampus.Configuration;
using MeetCampus.Data;
using MeetCampus.Data.Profiles;
using MeetCampus.Data.Safety;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Matching.Services;
using MeetCampus.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Matching;

public sealed class MatchEligibilityServiceTests(PostgreSqlContainerFixture fixture) : IClassFixture<PostgreSqlContainerFixture>
{
    [Theory]
    [InlineData("30000000-0000-0000-0000-000000000001")]
    [InlineData("30000000-0000-0000-0000-000000000002")]
    [InlineData("30000000-0000-0000-0000-000000000003")]
    [InlineData("30000000-0000-0000-0000-000000000004")]
    public async Task WhenEligibleMembersShareAnIntentThenTheyCanMatch(string intentId)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), intentId);
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), intentId);
        var service = CreateMatchService(scope.ServiceProvider);

        var result = await service.IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken);

        Assert.True(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenEitherMemberBlocksTheOtherThenTheyCannotMatch(bool firstBlocksSecond)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        db.UserBlocks.Add(new UserBlock
        {
            Id = Guid.NewGuid(), BlockerUserId = firstBlocksSecond ? first.Id : second.Id,
            BlockedUserId = firstBlocksSecond ? second.Id : first.Id, CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateMatchService(scope.ServiceProvider).IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public async Task WhenMemberOptsOutThenPairCannotMatch()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var lifecycle = await db.AccountLifecycles.SingleAsync(item => item.ApplicationUserId == second.Id, TestContext.Current.CancellationToken);
        lifecycle.DiscoverabilityOptIn = false;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateMatchService(scope.ServiceProvider).IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Theory]
    [InlineData("30000000-0000-0000-0000-000000000001", "30000000-0000-0000-0000-000000000003")]
    [InlineData("30000000-0000-0000-0000-000000000002", "30000000-0000-0000-0000-000000000001")]
    [InlineData("30000000-0000-0000-0000-000000000001", "30000000-0000-0000-0000-000000000002")]
    public async Task WhenMembersHaveDifferentIntentsThenTheyCannotMatch(string firstIntentId, string secondIntentId)
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), firstIntentId);
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), secondIntentId);

        var result = await CreateMatchService(scope.ServiceProvider).IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public async Task WhenAnySelectedPairMatchesThenMembersCanMatch()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), "30000000-0000-0000-0000-000000000002");
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), "30000000-0000-0000-0000-000000000003");
        var profiles = await db.UserProfiles.Where(profile => profile.ApplicationUserId == first.Id || profile.ApplicationUserId == second.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        db.UserProfileIntentions.AddRange(profiles.Select(profile => new UserProfileIntention
        {
            UserProfileId = profile.Id,
            UserIntentionId = Guid.Parse("30000000-0000-0000-0000-000000000001")
        }));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateMatchService(scope.ServiceProvider).IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken);

        Assert.True(result);
    }

    [Fact]
    public async Task WhenMemberHasNoIntentsThenTheyCannotMatch()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var intentions = await db.UserProfileIntentions.Where(item => item.UserProfile.ApplicationUserId == first.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        db.UserProfileIntentions.RemoveRange(intentions);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateMatchService(scope.ServiceProvider).IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public async Task WhenIntentHasNoRuleThenConfigurationErrorIsThrownEvenIfAnotherPairMatches()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var second = await CreateEligibleUserAsync(db, scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        var profile = await db.UserProfiles.SingleAsync(item => item.ApplicationUserId == first.Id, TestContext.Current.CancellationToken);
        var unknownIntent = new UserIntention { Id = Guid.NewGuid(), Code = $"unknown-{Guid.NewGuid():N}", Name = "Unknown", DisplayKey = "Unknown" };
        db.UserIntentions.Add(unknownIntent);
        db.UserProfileIntentions.Add(new UserProfileIntention { UserProfileId = profile.Id, UserIntentionId = unknownIntent.Id });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateMatchService(scope.ServiceProvider)
            .IsEligibleForMatchingAsync(first, second, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenMemberIsComparedWithThemselvesThenTheyCannotMatch()
    {
        using var services = CreateServices();
        await using var scope = services.CreateAsyncScope();
        var user = new ApplicationUser { Id = Guid.NewGuid() };

        var result = await CreateMatchService(scope.ServiceProvider).IsEligibleForMatchingAsync(user, user, TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenEitherUserIsNullThenMatchingThrows(bool firstIsNull)
    {
        using var services = CreateServices();
        await using var scope = services.CreateAsyncScope();
        var user = new ApplicationUser { Id = Guid.NewGuid() };

        await Assert.ThrowsAsync<ArgumentNullException>(() => CreateMatchService(scope.ServiceProvider)
            .IsEligibleForMatchingAsync(firstIsNull ? null! : user, firstIsNull ? user : null!, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenEitherUserIdIsEmptyThenMatchingThrows(bool firstIsEmpty)
    {
        using var services = CreateServices();
        await using var scope = services.CreateAsyncScope();
        var empty = new ApplicationUser { Id = Guid.Empty };
        var user = new ApplicationUser { Id = Guid.NewGuid() };

        await Assert.ThrowsAsync<ArgumentException>(() => CreateMatchService(scope.ServiceProvider)
            .IsEligibleForMatchingAsync(firstIsEmpty ? empty : user, firstIsEmpty ? user : empty, TestContext.Current.CancellationToken));
    }

    private ServiceProvider CreateServices(string? connectionString = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(connectionString ?? fixture.ConnectionString));
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<ApplicationDbContext>();
        return services.BuildServiceProvider();
    }

    private async Task<ServiceProvider> CreateServicesAsync()
    {
        var databaseName = $"matching_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName, Pooling = false }.ConnectionString;
        var provider = CreateServices(connectionString);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    private static MatchEligibilityService CreateMatchService(IServiceProvider services)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        return new MatchEligibilityService(db, new AccountEligibilityService(db, services.GetRequiredService<UserManager<ApplicationUser>>(), Options.Create(new ContactOptions())));
    }

    private static async Task<ApplicationUser> CreateEligibleUserAsync(ApplicationDbContext db, UserManager<ApplicationUser> userManager, string intentId = "30000000-0000-0000-0000-000000000001")
    {
        var email = $"matching-{Guid.NewGuid():N}@example.edu";
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        Assert.True((await userManager.CreateAsync(user, "Test-password1!")).Succeeded);
        var profile = new UserProfile
        {
            Id = Guid.NewGuid(), ApplicationUserId = user.Id, DisplayName = "Member",
            StudyDomainId = Guid.Parse("10000000-0000-0000-0000-000000000011"),
            SchoolId = Guid.Parse("20000000-0000-0000-0000-000000000002"),
            LanguageId = Guid.Parse("70000000-0000-0000-0000-000000000001"),
            EthnicityId = Guid.Parse("40000000-0000-0000-0000-000000000001")
        };
        db.UserProfiles.Add(profile);
        db.UserProfileIntentions.Add(new UserProfileIntention { UserProfileId = profile.Id, UserIntentionId = Guid.Parse(intentId) });
        db.UserProfileImages.Add(new UserProfileImage { Id = Guid.NewGuid(), UserProfileId = profile.Id, ImageKey = $"match/{user.Id:N}.webp", IsAvatar = true });
        db.AccountLifecycles.Add(new AccountLifecycle { ApplicationUserId = user.Id, Status = AccountStatus.Active, DiscoverabilityOptIn = true });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return user;
    }
}
