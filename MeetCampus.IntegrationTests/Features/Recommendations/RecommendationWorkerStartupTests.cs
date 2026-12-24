using MeetCampus.Configuration;
using MeetCampus.Features.Recommendations.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed class RecommendationWorkerStartupTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task WorkerRegistrationFollowsStartupConfiguration(string? configuredValue, bool expectedEnabled)
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Timeout=1");
                if (configuredValue is not null)
                    builder.UseSetting("Matching:StartRecommendationWorkerAtLaunch", configuredValue);
            });

        var services = factory.Services;

        Assert.Equal(expectedEnabled, services.GetRequiredService<IOptions<MatchingOptions>>().Value.StartRecommendationWorkerAtLaunch);
        Assert.Equal(expectedEnabled, services.GetServices<IHostedService>().OfType<RecommendationBatchWorker>().Any());
    }

    [Fact]
    public void MissingWorkerSettingDefaultsToDisabled()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.False(configuration.GetValue<bool>("Matching:StartRecommendationWorkerAtLaunch"));
        Assert.False(new MatchingOptions().StartRecommendationWorkerAtLaunch);
    }
}
