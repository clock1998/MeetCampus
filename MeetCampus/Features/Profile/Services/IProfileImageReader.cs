namespace MeetCampus.Features.Profile.Services;

public interface IProfileImageReader
{
    Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default);
}
