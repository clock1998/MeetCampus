using MeetCampus.Data;
using Microsoft.EntityFrameworkCore;

namespace MeetCampus.Features.Recommendations.Services;

internal static class RecommendationViewerLock
{
    internal static Task AcquireAsync(ApplicationDbContext dbContext, Guid viewerId, CancellationToken cancellationToken)
    {
        var lockKey = $"MeetCampus:recommendations:{viewerId:D}";
        return dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
    }
}
