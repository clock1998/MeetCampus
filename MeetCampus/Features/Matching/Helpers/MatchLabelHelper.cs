using MeetCampus.Features.Matching.Models;

namespace MeetCampus.Features.Matching.Helpers;

internal static class MatchLabelHelper
{
    internal static MatchLabel GetMatchLabel(decimal score) => score switch
    {
        >= 80m => MatchLabel.Strong,
        >= 60m => MatchLabel.Good,
        _ => MatchLabel.Potential
    };
}
