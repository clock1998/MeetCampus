using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Recommendations.Services;
using MeetCampus.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace MeetCampus.Features.Recommendations.Controllers;

[ApiController]
[Route("api/recommendations")]
[Authorize]
public sealed class RecommendationsController(
    AccountEligibilityService accountEligibilityService,
    UserManager<ApplicationUser> userManager,
    RecommendationRetrievalService retrievalService) : ControllerBase
{
    [HttpGet("availability")]
    public async Task<ActionResult<RecommendationAvailabilityResponse>> GetAvailabilityAsync(
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var eligibility = await accountEligibilityService.GetEligibilityAsync(user, cancellationToken);
        return Ok(new RecommendationAvailabilityResponse(eligibility.IsEligibleForDiscoverability));
    }

    [HttpGet]
    [HttpGet("current")]
    public async Task<ActionResult<RecommendationListResponse>> GetCurrentAsync(
        [FromQuery] string culture = "en",
        CancellationToken cancellationToken = default)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        if (!CultureHelper.IsSupportedCulture(culture))
            return BadRequest(new ProblemDetails { Title = "Unsupported recommendation culture", Detail = "Supported cultures are 'en' and 'fr'." });

        var response = await retrievalService.GetCurrentAsync(user, cancellationToken, culture);
        return Ok(response);
    }
}
