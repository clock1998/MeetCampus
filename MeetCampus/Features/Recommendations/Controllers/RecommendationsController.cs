using MeetCampus.Configuration;
using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data.Matching;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Profile.Services;
using MeetCampus.Features.Recommendations.Models;
using MeetCampus.Features.Recommendations.Services;
using MeetCampus.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace MeetCampus.Features.Recommendations.Controllers;

[ApiController]
[Route("api/recommendations")]
[Authorize]
public sealed class RecommendationsController(
    AccountEligibilityService accountEligibilityService,
    UserManager<ApplicationUser> userManager,
    RecommendationRetrievalService retrievalService,
    RecommendationDecisionService decisionService,
    IOptions<MatchingOptions> matchingOptions,
    IProfileImageReader imageReader) : ControllerBase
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
        Response.Headers.CacheControl = "private, no-store";
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        if (!CultureHelper.IsSupportedCulture(culture))
            return BadRequest(new ProblemDetails { Title = "Unsupported recommendation culture", Detail = "Supported cultures are 'en' and 'fr'." });

        var response = await retrievalService.GetCurrentAsync(user, cancellationToken, culture);
        return Ok(response);
    }

    [HttpGet("{itemId:guid}/details")]
    public async Task<ActionResult<RecommendationDetailsResponse>> GetDetailsAsync(Guid itemId, [FromQuery] string culture = "en", CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        if (!CultureHelper.IsSupportedCulture(culture))
            return BadRequest(new ProblemDetails { Title = "Unsupported recommendation culture" });

        var details = await retrievalService.GetDetailsAsync(user, itemId, culture, cancellationToken);
        return details is null ? NotFound() : Ok(details);
    }

    [HttpGet("{itemId:guid}/image")]
    [HttpGet("{itemId:guid}/images/{imageId:guid}")]
    public async Task<IActionResult> GetImageAsync(Guid itemId, Guid? imageId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        var key = await retrievalService.GetImageKeyAsync(user, itemId, imageId, cancellationToken);
        if (key is null)
            return NotFound();
        var image = await imageReader.ReadAsync(key, cancellationToken);
        return image is null ? NotFound() : File(image, "image/webp");
    }

    [HttpPost("clear-unavailable-saved")]
    [EnableRateLimiting("recommendation-decisions")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ClearUnavailableSavedAsync(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var status = await decisionService.ClearUnavailableSavedAsync(user.Id, cancellationToken);
        return status switch
        {
            RecommendationDecisionStatus.Applied => NoContent(),
            RecommendationDecisionStatus.Unavailable => Conflict(new ProblemDetails { Title = "unavailable" }),
            _ => throw new InvalidOperationException("Unknown recommendation cleanup status.")
        };
    }

    [HttpPost("{itemId:guid}/save")]
    [EnableRateLimiting("recommendation-decisions")]
    [ValidateAntiForgeryToken]
    public Task<ActionResult<RecommendationDecisionResponse>> SaveAsync(Guid itemId, CancellationToken cancellationToken) =>
        DecideAsync(itemId, RecommendationDecision.Saved, cancellationToken);

    [HttpPost("{itemId:guid}/pass")]
    [EnableRateLimiting("recommendation-decisions")]
    [ValidateAntiForgeryToken]
    public Task<ActionResult<RecommendationDecisionResponse>> PassAsync(Guid itemId, CancellationToken cancellationToken) =>
        DecideAsync(itemId, RecommendationDecision.Passed, cancellationToken);

    [HttpPost("{itemId:guid}/interest")]
    [EnableRateLimiting("recommendation-decisions")]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult<RecommendationDecisionResponse>> ShowInterestAsync(Guid itemId, CancellationToken cancellationToken)
    {
        if (!matchingOptions.Value.EnableRecommendationInterest)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "interest_not_available"
            });

        return await DecideAsync(itemId, RecommendationDecision.Interested, cancellationToken);
    }

    private async Task<ActionResult<RecommendationDecisionResponse>> DecideAsync(
        Guid itemId, RecommendationDecision decision, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var status = await decisionService.DecideAsync(user.Id, itemId, decision, cancellationToken);
        return status switch
        {
            RecommendationDecisionStatus.Applied => Ok(new RecommendationDecisionResponse(itemId, decision.ToString())),
            RecommendationDecisionStatus.NotFound => NotFound(),
            RecommendationDecisionStatus.Unavailable => Conflict(new ProblemDetails { Title = "unavailable" }),
            RecommendationDecisionStatus.AlreadyDecided => Conflict(new ProblemDetails { Title = "already_decided" }),
            RecommendationDecisionStatus.SavedLimitReached => Conflict(new ProblemDetails { Title = "saved_limit_reached" }),
            RecommendationDecisionStatus.PendingLimitReached => Conflict(new ProblemDetails { Title = "pending_limit_reached" }),
            _ => throw new InvalidOperationException("Unknown recommendation decision status.")
        };
    }
}
