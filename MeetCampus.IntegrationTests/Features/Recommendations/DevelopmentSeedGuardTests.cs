extern alias Bootstrap;

using Bootstrap::MeetCampus.AdminBootstrap;
using Microsoft.Extensions.Options;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed class DevelopmentSeedGuardTests
{
    [Theory]
    [InlineData("Production", true)]
    [InlineData("Staging", true)]
    [InlineData("Development", false)]
    public async Task SeederRejectsNonDevelopmentOrDisabledConfiguration(string environmentName, bool enabled)
    {
        var seeder = new DevelopmentUserSeeder(
            new TestSeedHostEnvironment { EnvironmentName = environmentName },
            Options.Create(new DevelopmentSeedOptions { Enabled = enabled }), null!, null!, null!, null!);

        await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SeederRejectsMissingPasswordBeforeUsingDatabase()
    {
        var seeder = new DevelopmentUserSeeder(new TestSeedHostEnvironment(),
            Options.Create(new DevelopmentSeedOptions { Enabled = true }), null!, null!, null!, null!);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync(TestContext.Current.CancellationToken));
        Assert.Contains("DevelopmentSeed:Password", exception.Message);
    }
}
