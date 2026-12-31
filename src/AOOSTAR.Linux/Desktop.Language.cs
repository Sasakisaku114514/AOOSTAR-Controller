using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal static class DesktopLanguage
{
    internal static readonly (string Code, string Name)[] Choices =
    [
        ("zh-CN", "简体中文"), ("zh-TW", "繁體中文"), ("en", "English"),
        ("ja", "日本語"), ("de", "Deutsch"), ("ru", "Русский"), ("es", "Español")
    ];
    private static readonly Dictionary<string, string[]> Labels = Load();
    private static Dictionary<string, string[]> Load()
    {
        using var reader = new StreamReader(typeof(DesktopLanguage).Assembly.GetManifestResourceStream("desktop.languages")!);
        var keys = reader.ReadLine()!.Split('\t');
        var columns = Choices.Select(x => Array.IndexOf(keys, x.Code)).ToArray();
        Dictionary<string, string[]> result = new(StringComparer.Ordinal);
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            if (fields.Length != keys.Length || fields.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException(fields[0]);
            result.Add(fields[0], columns.Select(i => i < 0 ? "" : fields[i]).ToArray());
        }
        return result;
    }

    internal static string Translate(int index, string english, string chinese)
    {
        if (Choices[index].Code == "en") return english;
        if (index == 0) return chinese;
        return Labels.TryGetValue(chinese, out var row) ? row[index] : english;
    }
}

internal sealed partial class Desktop
{
    private int language = chinese ? 0 : 2;
    private bool zh => language == 0;
    private string L(string en, string cn) => DesktopLanguage.Translate(language, en, cn);

    private void ChooseLanguage(int selection)
    {
        language = selection;
        prefs.Language = DesktopLanguage.Choices[language].Code;
        SavePreferences();
        if (page == "languages") Navigate("settings");
        else Render();
    }

    private void Languages(nint parent)
    {
        var card = Card(parent, false);
        Heading(card, "settings", () => L("Language", "语言"));
        nint row = 0;
        for (int i = 0; i < DesktopLanguage.Choices.Length; i++)
        {
            int id = i;
            if (id % 2 == 0) row = Columns(card);
            var button = Button(row, () => (language == id ? "✓   " : "") + DesktopLanguage.Choices[id].Name,
                () => ChooseLanguage(id));
            bindings.Add(() =>
            {
                gtk_widget_set_name(button, language == id ? "modeSelected" : "mode");
                gtk_widget_set_sensitive(button, language == id ? 0 : 1);
            });
        }
        Box(row, false, 0);
    }
}
