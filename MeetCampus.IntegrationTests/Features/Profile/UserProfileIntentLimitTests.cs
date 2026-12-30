using MeetCampus.Contracts.Features.Profile;
using MeetCampus.Data;
using MeetCampus.Data.User;
using MeetCampus.Features.Profile.Services;
using MeetCampus.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Profile;

public sealed class UserProfileIntentLimitTests(PostgreSqlContainerFixture fixture) : IClassFixture<PostgreSqlContainerFixture>
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WhenOneOrTwoIntentionsAreSelectedThenProfileIsSaved(int count)
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        var request = CreateRequest(count);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));

        await service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken);

        Assert.Equal(count, await db.UserProfileIntentions.CountAsync(item => item.UserProfile.ApplicationUserId == user.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenThreeIntentionsAreSelectedThenProfileIsNotSaved()
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        var request = CreateRequest(3);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken));

        Assert.False(await db.UserProfiles.AnyAsync(profile => profile.ApplicationUserId == user.Id, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("jogn.ma@mail.mcgill.ca", "Jogn")]
    [InlineData("jogn.ma.smith@mail.mcgill.ca", "Jogn")]
    [InlineData("jANE.smith@example.edu", "JANE")]
    public async Task WhenProfileHasNoNameThenSetupUsesEmailDefault(string email, string expected)
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        user.Email = email;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));

        var response = await service.GetProfileSetupAsync(user.Id, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.Profile.DisplayName);
    }

    [Fact]
    public async Task WhenExistingProfileHasNoNameThenDefaultCanBeSaved()
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        user.Email = "jogn.ma@mail.mcgill.ca";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));
        var request = CreateRequest(1);
        await service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken);
        var profile = await db.UserProfiles.SingleAsync(TestContext.Current.CancellationToken);
        profile.DisplayName = " ";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var response = await service.GetProfileSetupAsync(user.Id, TestContext.Current.CancellationToken);
        Assert.Equal("Jogn", response.Profile.DisplayName);
        request.DisplayName = response.Profile.DisplayName;
        await service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken);

        Assert.Equal("Jogn", (await db.UserProfiles.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).DisplayName);
    }

    [Fact]
    public async Task WhenDisplayNameIsSavedThenItIsTrimmedAndReturnedByProfileSetup()
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        user.Email = "jogn.ma@mail.mcgill.ca";
        var request = CreateRequest(1);
        request.DisplayName = "  Alex  ";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));

        await service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken);
        var response = await service.GetProfileSetupAsync(user.Id, TestContext.Current.CancellationToken);

        Assert.Equal("Alex", response.Profile.DisplayName);
        Assert.Equal("Alex", (await db.UserProfiles.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task WhenDisplayNameIsMissingThenProfileIsNotSaved(string? name)
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        var request = CreateRequest(1);
        request.DisplayName = name;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken));
        Assert.False(await db.UserProfiles.AnyAsync(profile => profile.ApplicationUserId == user.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WhenDisplayNameExceedsEightyCharactersThenProfileIsNotSaved()
    {
        await using var db = await CreateContextAsync();
        var user = AddUser(db);
        var request = CreateRequest(1);
        request.DisplayName = new string('A', 81);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var storage = new S3ProfileImageStorage(Options.Create(new S3Options()));
        var service = new UserProfileService(db, new ProfileImageService(db, storage, NullLogger<ProfileImageService>.Instance));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateProfileAsync(user.Id, request, TestContext.Current.CancellationToken));
        Assert.False(await db.UserProfiles.AnyAsync(profile => profile.ApplicationUserId == user.Id, TestContext.Current.CancellationToken));
    }

    private async Task<ApplicationDbContext> CreateContextAsync()
    {
        var databaseName = $"profile_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options;
        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        return db;
    }

    private static ApplicationUser AddUser(ApplicationDbContext db)
    {
        var id = Guid.NewGuid();
        var user = new ApplicationUser { Id = id, UserName = $"intent-{id:N}@example.edu", SecurityStamp = Guid.NewGuid().ToString() };
        db.Users.Add(user);
        return user;
    }

    private static UpdateUserProfileRequest CreateRequest(int count) => new()
    {
        DisplayName = "Member",
        StudyDomainId = Guid.Parse("10000000-0000-0000-0000-000000000011"),
        SchoolId = Guid.Parse("20000000-0000-0000-0000-000000000002"),
        LanguageId = Guid.Parse("70000000-0000-0000-0000-000000000001"),
        EthnicityId = Guid.Parse("40000000-0000-0000-0000-000000000001"),
        IntentionIds = Enumerable.Range(1, count).Select(index => Guid.Parse($"30000000-0000-0000-0000-{index:000000000000}")).ToList()
    };
}
