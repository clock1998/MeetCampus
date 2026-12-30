using MeetCampus.Features.Recommendations.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

public sealed class RecommendationsControllerActivationTests
{
    // MVC builds controllers this way and fails when more than one constructor applies.
    [Fact]
    public void ControllerHasOneConstructorThatMvcCanUse() =>
        ActivatorUtilities.CreateFactory(typeof(RecommendationsController), Type.EmptyTypes);
}
