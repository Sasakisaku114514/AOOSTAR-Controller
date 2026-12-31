using System.Runtime.InteropServices;
using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private FanProfiles? library;
    private nint profileName;
    private FanProfile? selectedProfile;
    private int[] originalDraft = [];
    private ProfileResult profileResult;
    private bool DraftChanged => !draft.SequenceEqual(originalDraft);

    private void OpenFanDraft()
    {
        if (saveEnabled)
        {
            library ??= new(Path.Combine(Path.GetDirectoryName(ConfigPath)!, "fan-profiles.json"));
            profileResult = library.Read() ? ProfileResult.Ok : ProfileResult.File;
        }
        int[] points = control is { Fan: >= 0 and <= 2 } preset ? NexControl.Template(preset.Fan) :
            FanProfiles.ValidCurve(control?.Curve) ? control!.Curve! :
            FanProfiles.ValidCurve(prefs.SavedCurve) ? prefs.SavedCurve! : NexControl.Template(1);
        StartDraft(points);
    }

    private void StartDraft(int[] points, FanProfile? profile = null)
    {
        selectedProfile = profile;
        originalDraft = [.. points];
        draft = [.. points];
        if (profileResult != ProfileResult.File) profileResult = ProfileResult.Ok;
        changes = new();
        gtk_entry_set_text(profileName, profile?.Name ?? "");
        EditPoint(2);
    }

    private bool DiscardDraft() => !DraftChanged || Ask(L("Discard changes?", "放弃曲线修改？"),
        L("Unsaved edits to this curve will be lost.", "尚未保存的曲线修改将丢失。"), L("Discard", "放弃修改")) == 1;

    private string ProfileMessage(ProfileResult result) => result switch
    {
        ProfileResult.Name => L("Enter a name of 1–24 characters.", "请输入 1 至 24 个字符的名称。"),
        ProfileResult.Duplicate => L("That name is in use.", "配置名称已被使用。"),
        ProfileResult.Full => L("Up to 20 profiles. Delete one first.", "最多保存 20 份配置，请先删除一份。"),
        ProfileResult.Changed => L("This profile changed. Reload it.", "配置已变更，请重新载入。"),
        ProfileResult.Curve => L("Check point order and curve slope.", "请检查曲线点顺序和斜率。"),
        ProfileResult.File => L("Check the profile file and permissions.", "请检查配置文件和读写权限。"),
        _ => ""
    };

    private string DraftName => Marshal.PtrToStringUTF8(gtk_entry_get_text(profileName))?.Trim() ?? "";

    private void ProfilePage(nint profiles)
    {
        var head = Box(profiles, false, 8);
        Text(head, "fanHeading", () => L("New profile", "新建配置"), true);
        Button(head, () => L("Fan curve", "风扇曲线"), BackToCurve, style: "fanTab");
        var options = Box(profiles, true, 10, style: "curvePanel");
        Text(options, "reading", () => L("Start from a preset", "基于预设新建"));
        Text(options, "key", () => L("Edit a copy without changing the preset.", "选择一个预设作为起点，修改和保存副本不会改变原预设。"), true);
        var presets = Columns(options);
        for (int mode = 0; mode < 3; mode++)
        {
            int choice = mode;
            Button(presets, () => TierName(choice), () =>
            {
                if (!DiscardDraft()) return;
                editingFan = true;
                StartDraft(NexControl.Template(choice));
                BackToCurve();
            });
        }
        var settings = Box(profiles, true, 10);
        Text(settings, "key", () => L("Profile name (1–24 characters)", "配置名称（1 至 24 个字符）"));
        profileName = Add(settings, gtk_entry_new());
        var actions = Box(settings, false, 8, style: "profileBar");
        Button(actions, () => L("Save", "保存"), () => StoreProfile(false), style: "applyCurve");
        var copy = Button(actions, () => L("Save as", "另存为"), () => StoreProfile(true));
        var revert = Button(actions, () => L("Revert", "还原"), () => StartDraft(originalDraft, selectedProfile));
        var remove = Button(actions, () => L("Delete", "删除"), () =>
        {
            if (selectedProfile is not { } item || library == null ||
                Ask(L("Delete profile?", "删除配置？"), item.Name + "\n" +
                    L("The running curve will not change.", "当前运行的曲线不会改变。"), L("Delete", "删除")) != 1) return;
            profileResult = library.Delete(item);
            if (profileResult == ProfileResult.Ok)
            {
                selectedProfile = null;
                gtk_entry_set_text(profileName, "");
            }
            Render();
        }, style: "deleteProfile");
        Text(actions, "key", () => ProfileMessage(profileResult), true);
        bindings.Add(() =>
        {
            gtk_widget_set_visible(settings, library != null ? 1 : 0);
            gtk_widget_set_sensitive(copy, selectedProfile == null ? 0 : 1);
            gtk_widget_set_sensitive(remove, selectedProfile == null ? 0 : 1);
            gtk_widget_set_sensitive(revert, DraftChanged || DraftName != (selectedProfile?.Name ?? "") ? 1 : 0);
        });
        Connect(profileName, "changed", () =>
        {
            if (profileResult != ProfileResult.File) profileResult = ProfileResult.Ok;
            gtk_widget_set_sensitive(revert, DraftChanged || DraftName != (selectedProfile?.Name ?? "") ? 1 : 0);
        });
        Connect(profileName, "activate", () => StoreProfile(false));
        var list = Box(settings, true, 7);
        Text(list, "reading", () => L("Saved profiles", "已保存的配置"));
        var empty = Text(list, "key", () => L("No saved profiles", "暂无已保存的配置"));
        bindings.Add(() => gtk_widget_set_visible(empty, library?.Items.Length == 0 ? 1 : 0));
        for (int i = 0; i < FanProfiles.MaxCount; i++)
        {
            int index = i;
            FanProfile? Entry() => library?.Items.ElementAtOrDefault(index);
            bool Current() => selectedProfile != null && selectedProfile.Name == Entry()?.Name;
            var item = Button(list, () => (Current() ? "✓   " : "") + Entry()?.Name, () =>
            {
                if (Entry() is not { } profile || !DiscardDraft()) return;
                editingFan = true;
                StartDraft(profile.Points, profile);
                BackToCurve();
            });
            bindings.Add(() =>
            {
                gtk_widget_set_visible(item, Entry() == null ? 0 : 1);
                gtk_widget_set_name(item, Current() ? "modeSelected" : "mode");
            });
        }
    }

    private void BackToCurve()
    {
        profilesOpen = false;
        Render();
    }

    private void StoreProfile(bool copy)
    {
        if (library == null) return;
        string name = DraftName;
        profileResult = library.Save(name, draft, copy ? null : selectedProfile);
        if (profileResult == ProfileResult.Ok)
        {
            var entry = library.Items.Single(item => item.Name == name);
            editingFan = true;
            StartDraft(entry.Points, entry);
        }
        Render();
    }
}
