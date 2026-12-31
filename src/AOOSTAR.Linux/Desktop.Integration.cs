using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed class LoginEntry(string path, string launcher)
{
    private string Content => $"[Desktop Entry]\nType=Application\nName=AOOSTAR Monitor\nExec={launcher}\nX-AOOSTAR-Managed=true\n";

    internal static LoginEntry? Detect()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(home) || !Path.IsPathFullyQualified(config)) return null;
        var dir = Path.Combine(config, "autostart");
        if (AppContext.BaseDirectory.Contains("/.local/share/aoostar-lab/nex395/", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(home, ".local/share/applications/aoostar-nex395-lab.desktop")) && File.Exists("/usr/bin/gtk-launch"))
            return new(Path.Combine(dir, "aoostar-nex395-lab.desktop"), "/usr/bin/gtk-launch aoostar-nex395-lab");
        if (Environment.ProcessPath == null || !File.Exists("/usr/bin/aoostar-linux")) return null;
        return Environment.ProcessPath is "/usr/lib/aoostar-linux/aoostar-linux" or "/usr/bin/aoostar-linux"
            ? new(Path.Combine(dir, "aoostar-linux.desktop"), "/usr/bin/aoostar-linux --desktop") : null;
    }

    internal bool? State()
    {
        try
        {
            var entry = new FileInfo(path);
            if (entry.LinkTarget != null) return null;
            if (!entry.Exists) return false;
            return entry.Length < 1024 && File.ReadAllText(path) == Content ? true : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal bool Set(bool enabled)
    {
        try
        {
            if (State() is not bool current) return false;
            if (current == enabled) return true;
            if (enabled)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(file);
                writer.Write(Content);
            }
            else File.Delete(path);
            return State() == enabled;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal sealed partial class Desktop
{
    private long deviceCopied;
    private string? exportPath;
    private bool exportFailed, openFailed;

    internal static string DeviceText(Snapshot s, string machine) =>
        string.Join('\n', machine, s.Processor ?? "—", $"BIOS  {s.BiosVersion ?? "—"}  ·  {s.BiosDate ?? "—"}",
            string.Join("  ·  ", s.Os ?? "Linux", s.Kernel ?? "—"), $"AOOSTAR Monitor  {s.Version}");

    private void CopyDevice()
    {
        if (latest == null) return;
        var clipboard = gtk_clipboard_get(gdk_atom_intern("CLIPBOARD", 0));
        gtk_clipboard_set_text(clipboard, DeviceText(latest, DisplayModel), -1);
        deviceCopied = Environment.TickCount64 + 1800;
        Render();
    }

    internal static string ExportSnapshot(Snapshot snapshot, bool chinese, string folder)
    {
        var path = Path.Combine(folder, $"AOOSTAR-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.html");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        using var writer = new StreamWriter(file);
        writer.Write(Report.Html(snapshot, chinese));
        return path;
    }

    private void Export()
    {
        if (latest == null) return;
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        exportPath = null;
        openFailed = false;
        try
        {
            if (Path.IsPathFullyQualified(folder)) exportPath = ExportSnapshot(latest, zh, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        exportFailed = exportPath == null;
        Render();
    }

    private void Open(string uri)
    {
        openFailed = gtk_show_uri_on_window(window, uri, 0, 0) == 0;
        Render();
    }

    private void Diagnostics(nint parent)
    {
        var card = Card(parent, false);
        var row = Box(card, false, 10);
        Text(row, "section", () => L("Diagnostics", "诊断与反馈"), true);
        var save = Button(row, () => L("Save report", "保存报告"), Export, 'e');
        bindings.Add(() => gtk_widget_set_sensitive(save, latest == null ? 0 : 1));
        var open = Button(row, () => L("Open report", "打开报告"), () =>
        {
            if (exportPath != null) Open(new Uri(exportPath).AbsoluteUri);
        });
        bindings.Add(() => gtk_widget_set_visible(open, exportPath != null ? 1 : 0));
        Button(row, () => "GitHub Issues", () => Open("https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues"));
        Text(card, "key", () => exportFailed ? L("Could not save report", "报告保存失败") :
            openFailed ? L("Could not open link", "无法打开链接") :
            exportPath ?? L("Save locally. Check the file before sharing.", "报告仅保存在本机，分享前请检查内容。"), true);
        Text(card, "key", () => L("Include the problem time, steps and report. Omit private information.",
            "反馈时请提供发生时间、复现步骤和诊断报告，注意隐去个人信息。"), true);
    }
}
