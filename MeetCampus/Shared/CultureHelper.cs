namespace MeetCampus.Shared;

internal static class CultureHelper
{
    internal static bool IsSupportedCulture(string? culture) => culture is "en" or "fr";

    internal static bool IsFrenchCulture(string culture)
    {
        if (!IsSupportedCulture(culture))
            throw new ArgumentException("Supported cultures are 'en' and 'fr'.", nameof(culture));

        return culture == "fr";
    }
}
