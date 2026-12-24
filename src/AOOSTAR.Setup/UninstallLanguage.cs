using System.Globalization;
using System.Text.Json;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.Setup;

internal static class UninstallLanguage
{
    internal static string Resolve(string localAppData, string? installer, CultureInfo culture)
        => LocalizationLanguage.Resolve(ReadChoice(localAppData), installer, culture);

    private static string? ReadChoice(string localAppData)
    {
        if (string.IsNullOrWhiteSpace(localAppData)) return null;
        try
        {
            var file = Path.Combine(localAppData, "AOOSTARController", "ui-prefs.json");
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > 2_097_152) return null;
            using var json = JsonDocument.Parse(input);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("language", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
