using System.Globalization;

namespace MeetCampus.Shared;

internal static class CultureHelper
{
    internal static bool IsFrenchCulture()
    {
        var culture = CultureInfo.CurrentUICulture;
        return culture.TwoLetterISOLanguageName.Equals("fr", StringComparison.OrdinalIgnoreCase);
    }
}
