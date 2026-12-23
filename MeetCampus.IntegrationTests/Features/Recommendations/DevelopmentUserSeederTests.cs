extern alias Bootstrap;

using Bootstrap::MeetCampus.AdminBootstrap;
using MeetCampus.Configuration;
using MeetCampus.Contracts.Features.Administration;
using MeetCampus.Contracts.Features.Auth;
using MeetCampus.Data;
using MeetCampus.Data.Questionnaire;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Auth.Infrastructure;
using MeetCampus.Features.Auth.Models;
using MeetCampus.Features.Auth.Services;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Recommendations.Services;
using MeetCampus.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed class DevelopmentUserSeederTests(PostgreSqlContainerFixture fixture) : IClassFixture<PostgreSqlContainerFixture>
{
    private const string TestPassword = "Test-password1!";

    [Fact]
    public async Task SeededScenariosAreIdempotentAndWorkerMatchesEligibleUsers()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var seeder = scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>();
        var uploader = scope.ServiceProvider.GetRequiredService<TestSeedImageUploader>();
        var users = scope.ServiceProvider.GetRequiredService<IOptions<DevelopmentSeedOptions>>().Value.Users;
        var ct = TestContext.Current.CancellationToken;

        await seeder.SeedAsync(ct);
        await seeder.SeedAsync(ct);

        Assert.Equal(5, await db.Users.CountAsync(ct));
        Assert.Equal(5, await db.UserProfileImages.CountAsync(ct));
        Assert.Equal(5, uploader.UploadCount);
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var eligibility = scope.ServiceProvider.GetRequiredService<AccountEligibilityService>();
        var failures = new[] { AccountEligibilityFailure.None, AccountEligibilityFailure.None,
            AccountEligibilityFailure.DiscoverabilityNotOptedIn, AccountEligibilityFailure.DiscoverabilityNotOptedIn,
            AccountEligibilityFailure.AnswersIncomplete };
        var authService = scope.ServiceProvider.GetRequiredService<AuthService>();
        var httpContextAccessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        for (var i = 0; i < users.Count; i++)
        {
            var user = await manager.FindByIdAsync(users[i].Id.ToString());
            Assert.NotNull(user);
            Assert.Equal(failures[i], (await eligibility.GetEligibilityAsync(user, ct)).Failures);
            httpContextAccessor.HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var login = await authService.LoginAsync(new LoginAttempt(user.Email!, TestPassword, false, null, null));
            Assert.True(login.Succeeded);
        }

        var worker = new RecommendationBatchWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new MatchingOptions { WorkerRetryIntervalMinutes = 1 }), TimeProvider.System,
            services.GetRequiredService<ILogger<RecommendationBatchWorker>>());
        await worker.StartAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (await db.RecommendationBatches.AsNoTracking().CountAsync(timeout.Token) < 2)
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var batches = await db.RecommendationBatches.AsNoTracking().Include(batch => batch.Items).ToListAsync(ct);
        Assert.Equal(2, batches.Count);
        Assert.Equal(users.Take(2).Select(user => user.Id).Order(), batches.Select(batch => batch.ViewerUserId).Order());
        foreach (var batch in batches)
        {
            var item = Assert.Single(batch.Items);
            Assert.Contains(item.CandidateUserId, users.Take(2).Select(user => user.Id));
            Assert.NotEqual(batch.ViewerUserId, item.CandidateUserId);
        }
    }

    [Fact]
    public async Task ConflictingAccountIsRejectedBeforeCreatingOtherUsers()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<IOptions<DevelopmentSeedOptions>>().Value.Users;
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var conflict = new ApplicationUser { Id = Guid.NewGuid(), UserName = users[4].Email, Email = users[4].Email };
        Assert.True((await manager.CreateAsync(conflict)).Succeeded);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>()
            .SeedAsync(TestContext.Current.CancellationToken));

        Assert.Equal(1, await db.Users.CountAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await db.UserProfileImages.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailedImageUploadCanBeRetriedWithoutDuplicatingAccounts()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var seeder = scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>();
        var uploader = scope.ServiceProvider.GetRequiredService<TestSeedImageUploader>();
        var ct = TestContext.Current.CancellationToken;
        uploader.FailNextUpload = true;

        await Assert.ThrowsAsync<IOException>(() => seeder.SeedAsync(ct));
        Assert.Equal(1, await db.Users.CountAsync(ct));
        Assert.Equal(0, await db.UserProfileImages.CountAsync(ct));

        await seeder.SeedAsync(ct);

        Assert.Equal(5, await db.Users.CountAsync(ct));
        Assert.Equal(5, await db.UserProfileImages.CountAsync(ct));
        Assert.Equal(5, uploader.UploadCount);
    }

    [Fact]
    public async Task PreviousPasswordlessUsersAreUpgradedAndLegacyUnverifiedUserIsOptedOut()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var seeder = scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>();
        var users = scope.ServiceProvider.GetRequiredService<IOptions<DevelopmentSeedOptions>>().Value.Users;
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var ct = TestContext.Current.CancellationToken;
        await seeder.SeedAsync(ct);
        foreach (var seed in users)
        {
            var user = await manager.FindByIdAsync(seed.Id.ToString());
            Assert.NotNull(user);
            Assert.True((await manager.RemovePasswordAsync(user)).Succeeded);
        }
        var legacy = await manager.FindByIdAsync(users[3].Id.ToString());
        Assert.NotNull(legacy);
        legacy.EmailConfirmed = false;
        Assert.True((await manager.UpdateAsync(legacy)).Succeeded);
        var lifecycle = await db.AccountLifecycles.SingleAsync(item => item.ApplicationUserId == legacy.Id, ct);
        lifecycle.DiscoverabilityOptIn = true;
        lifecycle.EmailVerifiedAt = null;
        await db.SaveChangesAsync(ct);

        await seeder.SeedAsync(ct);
        Assert.NotNull(lifecycle.EmailVerifiedAt);

        var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        foreach (var seed in users)
        {
            accessor.HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            Assert.True((await auth.LoginAsync(new LoginAttempt(seed.Email, TestPassword, false, null, null))).Succeeded);
        }
        Assert.Equal(AccountEligibilityFailure.DiscoverabilityNotOptedIn,
            (await scope.ServiceProvider.GetRequiredService<AccountEligibilityService>().GetEligibilityAsync(legacy, ct)).Failures);
    }

    [Fact]
    public async Task WeakPasswordIsRejectedBeforeCreatingUsers()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DevelopmentSeedOptions>>().Value;
        options.Password = "weak";

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>()
            .SeedAsync(TestContext.Current.CancellationToken));

        Assert.Equal(0, await db.Users.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ChangedConfiguredPasswordDoesNotResetExistingPasswords()
    {
        using var services = await CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var seeder = scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DevelopmentSeedOptions>>().Value;
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var ct = TestContext.Current.CancellationToken;
        await seeder.SeedAsync(ct);
        options.Password = "Different-password2!";

        await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync(ct));

        var user = await manager.FindByIdAsync(options.Users[0].Id.ToString());
        Assert.NotNull(user);
        Assert.True(await manager.CheckPasswordAsync(user, TestPassword));
        Assert.False(await manager.CheckPasswordAsync(user, options.Password));
    }

    private async Task<ServiceProvider> CreateServicesAsync()
    {
        var databaseName = $"development_seed_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName }.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(connectionString));
        services.AddMeetCampusIdentityCore().AddSignInManager();
        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddCookie(IdentityConstants.ApplicationScheme);
        services.AddHttpContextAccessor();
        services.AddScoped<AuthService>();
        services.AddSingleton<IHostEnvironment>(new TestSeedHostEnvironment());
        services.AddSingleton<IOptions<DevelopmentSeedOptions>>(Options.Create(new DevelopmentSeedOptions
        {
            Enabled = true,
            Password = TestPassword,
            Users = new[] { "Eligible", "Eligible", "OptedOut", "OptedOut", "MissingAnswers" }
                .Select((scenario, index) => new DevelopmentSeedUser
                {
                    Id = Guid.Parse($"f1000000-0000-4000-8000-{index + 1:D12}"),
                    Email = index == 3 ? "recommendation-unverified@seed.invalid" : $"user{index + 1}@seed.invalid", Scenario = scenario
                }).ToList()
        }));
        services.AddSingleton<IOptions<ContactOptions>>(Options.Create(new ContactOptions()));
        services.AddSingleton<IOptions<MatchingOptions>>(Options.Create(new MatchingOptions()));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddScoped<AccountEligibilityService>();
        services.AddScoped<MatchEligibilityService>();
        services.AddScoped<ScoringInputService>();
        services.AddScoped<MatchEvaluationService>();
        services.AddScoped<CandidateScreeningService>();
        services.AddScoped<RecommendationBatchService>();
        services.AddScoped<TestSeedImageUploader>();
        services.AddScoped<ISeedImageUploader>(provider => provider.GetRequiredService<TestSeedImageUploader>());
        services.AddScoped<DevelopmentUserSeeder>();
        var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        db.Questions.Add(new Question
        {
            Id = Guid.NewGuid(), Code = "development-seed-test", CategoryId = Guid.Parse("80000000-0000-0000-0000-000000000001"),
            Type = QuestionType.SingleChoice, ScoringWeight = 0.5m, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Options = [new QuestionOption { Id = Guid.NewGuid(), OptionCode = "yes", SortOrder = 0 }]
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return provider;
    }
}
