namespace MeetCampus.AdminBootstrap;

public sealed class DevelopmentSeedOptions
{
    public bool Enabled { get; set; }
    public string Password { get; set; } = string.Empty;
    public List<DevelopmentSeedUser> Users { get; set; } = [];
}
