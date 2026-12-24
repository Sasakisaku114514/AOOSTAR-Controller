using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.Setup;

internal static class InstallLanguageMap
{
    internal const string UiChinese = LocalizationLanguage.Default;

    // 安装器的法语、西班牙语在主程序尚无对应资源，沿用英文回退。
    internal static string ToUiLanguage(string? installerLang) =>
        string.IsNullOrWhiteSpace(installerLang)
            ? UiChinese
            : LocalizationLanguage.Normalize(installerLang) ?? LocalizationLanguage.English;
}
