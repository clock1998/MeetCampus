namespace MeetCampus.AdminBootstrap;

public interface ISeedImageUploader
{
    Task UploadAsync(Guid userId, CancellationToken cancellationToken);
}
