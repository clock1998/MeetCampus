using MeetCampus.Features.Profile.Services;
using Microsoft.AspNetCore.Http;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MeetCampus.AdminBootstrap;

public sealed class SeedImageUploader(ProfileImageService profileImageService) : ISeedImageUploader
{
    public async Task UploadAsync(Guid userId, CancellationToken cancellationToken)
    {
        using var image = new Image<Rgba32>(128, 128, new Rgba32(100, 145, 180));
        await using var content = new MemoryStream();
        await image.SaveAsPngAsync(content, cancellationToken);
        content.Position = 0;
        var file = new FormFile(content, 0, content.Length, "image", "development-seed.png");
        await profileImageService.UploadProfileImagesAsync(userId, [file], cancellationToken);
    }
}
