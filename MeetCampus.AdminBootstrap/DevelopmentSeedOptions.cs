namespace MeetCampus.AdminBootstrap;

public sealed class DevelopmentSeedOptions
{
    public string Password { get; set; } = string.Empty;
    public List<DevelopmentSeedUser> Users { get; set; } = [];
}
