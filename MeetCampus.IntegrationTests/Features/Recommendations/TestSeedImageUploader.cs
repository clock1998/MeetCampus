extern alias Bootstrap;

using Bootstrap::MeetCampus.AdminBootstrap;
using MeetCampus.Data;
using MeetCampus.Data.Profiles;
using Microsoft.EntityFrameworkCore;

namespace MeetCampus.IntegrationTests.Features.Recommendations;

internal sealed class TestSeedImageUploader(ApplicationDbContext dbContext) : ISeedImageUploader
{
    public int UploadCount { get; private set; }
    public bool FailNextUpload { get; set; }

    public async Task UploadAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (FailNextUpload)
        {
            FailNextUpload = false;
            throw new IOException("Simulated image upload failure.");
        }

        var profileId = await dbContext.UserProfiles.Where(profile => profile.ApplicationUserId == userId)
            .Select(profile => profile.Id).SingleAsync(cancellationToken);
        dbContext.UserProfileImages.Add(new UserProfileImage
        {
            Id = Guid.NewGuid(), UserProfileId = profileId, ImageKey = $"test/{userId:N}.webp", IsAvatar = true
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        UploadCount++;
    }
}
