using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

internal sealed class TestSeedHostEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = Environments.Development;
    public string ApplicationName { get; set; } = "MeetCampus.IntegrationTests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
