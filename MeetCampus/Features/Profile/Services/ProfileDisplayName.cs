namespace MeetCampus.Features.Profile.Services;

internal static class ProfileDisplayName
{
    public static string Resolve(string? displayName, string email) =>
        string.IsNullOrWhiteSpace(displayName)
            ? char.ToUpperInvariant(email.Split('.')[0][0]) + email.Split('.')[0][1..]
            : displayName;
}
