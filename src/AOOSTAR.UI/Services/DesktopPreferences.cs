using System.Windows;
using AOOSTAR.UI.Services.Diagnostics;
using System.Windows.Media;
using Microsoft.Win32;

namespace AOOSTAR.UI.Services;

internal static class DesktopPreferences
{
    private const string Path = @"Software\AOOSTARController\Desktop";
    public static string Read(string key)
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(Path); return k?.GetValue(key) as string ?? ""; }
        catch (Exception ex) { UiLog.Write("preferences", ex.GetType().Name); return ""; }
    }
    public static bool Write(string key, string value)
    {
        try { using var k = Registry.CurrentUser.CreateSubKey(Path); k.SetValue(key, value); return true; }
        catch (Exception ex) { UiLog.Write("preferences", ex.GetType().Name); return false; }
    }
    public static bool PanelOff { get => Read("PanelOff") == "1"; set => Write("PanelOff", value ? "1" : "0"); }
    internal static bool PreferCapsule { get; private set; }
    internal static bool StyleSaved { get; private set; } = true;
    internal static void SelectCompactStyle(bool capsule)
    {
        PreferCapsule = capsule;
        StyleSaved = Write("GFlipCompact", capsule ? "capsule" : "panel");
    }

    internal static string CapsuleFullscreen { get; private set; } = "hide";
    internal static bool CapsuleSaved { get; private set; } = true;
    internal static string NormalizeCapsule(string value) => value is "edge" or "top" ? value : "hide";
    internal static void SelectCapsule(string value)
    {
        CapsuleFullscreen = NormalizeCapsule(value);
        CapsuleSaved = Write("CapsuleFullscreen", CapsuleFullscreen);
    }

    public static string Mode { get; private set; } = "System";
    private static ResourceDictionary? _light;
    internal static bool ThemeSaved { get; private set; } = true;
    internal static bool IsLight { get; private set; }
    internal static event Action? PaletteChanged;

    private static void NotifyPalette(bool light)
    {
        IsLight = light;
        PaletteChanged?.Invoke();
    }
    public static void Initialize()
    {
        PreferCapsule = Read("GFlipCompact") == "capsule";
        CapsuleFullscreen = NormalizeCapsule(Read("CapsuleFullscreen"));
        Mode = Read("Theme") switch { "Light" => "Light", "Dark" => "Dark", _ => "System" };
        Apply();
        SystemEvents.UserPreferenceChanged += Changed;
    }
    public static void Stop() => SystemEvents.UserPreferenceChanged -= Changed;
    private static void Changed(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode == "System") System.Windows.Application.Current?.Dispatcher.InvokeAsync(Apply);
    }
    public static bool Select(string mode)
    {
        Mode = mode;
        Apply();
        ThemeSaved = Write("Theme", mode);
        return ThemeSaved;
    }
    private static void Apply()
    {
        bool light = Mode == "Light";
        if (Mode == "System")
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                light = key?.GetValue("AppsUseLightTheme") is 1;
            }
            catch (Exception ex) { UiLog.Write("theme", ex.GetType().Name); }
        }
        ApplyPalette(light);
    }
    internal static void ApplyPalette(bool light)
    {
        var dictionaries = System.Windows.Application.Current.Resources.MergedDictionaries;
        if (!light)
        {
            if (_light != null && dictionaries.Contains(_light))
            {
                dictionaries.Remove(_light);
                NotifyPalette(false);
            }
            return;
        }
        if (_light != null && dictionaries.Contains(_light)) return;
        var palette = new ResourceDictionary();
        void Add(string name, byte r, byte g, byte b, byte alpha = 255)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, r, g, b)); // ui2.0:allow-color-literal Light palette token factory
            brush.Freeze();
            palette.Add("Brush." + name, brush);
        }
        Add("Window", 237, 242, 249); Add("Panel", 255, 255, 255);
        Add("Sunken", 241, 246, 252); Add("Raised", 247, 250, 255);
        Add("Border", 201, 216, 234); Add("TextPrimary", 16, 32, 56);
        Add("TextSecondary", 53, 76, 103); Add("TextMuted", 77, 99, 127);
        Add("Warn", 150, 80, 0); Add("Danger", 171, 31, 55);
        Add("Accent", 0, 100, 157); Add("AccentSubtle", 220, 241, 255);
        Add("Scrim", 12, 25, 45, 148);
        dictionaries.Add(_light = palette);
        NotifyPalette(true);
    }
}
