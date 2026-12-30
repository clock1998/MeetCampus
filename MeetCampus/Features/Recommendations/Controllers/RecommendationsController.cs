using MeetCampus.Contracts.Features.Recommendations;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Recommendations.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace MeetCampus.Features.Recommendations.Controllers;

[ApiController]
[Route("api/recommendations")]
[Authorize]
public sealed class RecommendationsController : ControllerBase
{
    private readonly AccountEligibilityService _accountEligibilityService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RecommendationRetrievalService? _retrievalService;

    public RecommendationsController(
        AccountEligibilityService accountEligibilityService,
        UserManager<ApplicationUser> userManager)
    {
        _accountEligibilityService = accountEligibilityService;
        _userManager = userManager;
    }

    public RecommendationsController(
        AccountEligibilityService accountEligibilityService,
        UserManager<ApplicationUser> userManager,
        RecommendationRetrievalService retrievalService)
    {
        _accountEligibilityService = accountEligibilityService;
        _userManager = userManager;
        _retrievalService = retrievalService;
    }

    [HttpGet("availability")]
    public async Task<ActionResult<RecommendationAvailabilityResponse>> GetAvailabilityAsync(
        CancellationToken cancellationToken)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var eligibility = await _accountEligibilityService.GetEligibilityAsync(user, cancellationToken);
        return Ok(new RecommendationAvailabilityResponse(eligibility.IsEligibleForDiscoverability));
    }

    [HttpGet]
    [HttpGet("current")]
    public async Task<ActionResult<RecommendationListResponse>> GetCurrentAsync(
        CancellationToken cancellationToken)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        if (_retrievalService is null)
            return StatusCode(StatusCodes.Status500InternalServerError);

        var response = await _retrievalService.GetCurrentAsync(user, cancellationToken);
        return Ok(response);
    }
}
