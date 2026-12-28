using System.Diagnostics;
using System.IO;
using System.Windows;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services;

internal static class UsageNotice
{
    internal const string Revision = "1.1.1";
    internal const string Key = "UsageNotice";
    internal const string Acknowledged = "accepted:" + Revision;

    internal static bool Decide(string saved, Func<string?> prompt, Func<string, bool> persist)
    {
        if (saved == Revision) return true;
        return prompt() == Acknowledged && persist(Revision);
    }

    internal static bool MatchesInstallation(string? revision, string? root, string? executable) =>
        revision == Revision && !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root)
        && string.Equals(Path.Combine(root, "ui", "AOOSTARController.UI.exe"), executable, StringComparison.OrdinalIgnoreCase);

    private static bool AcceptedDuringSetup()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController");
        if (key is null) return false;
        var revision = key.GetValue("UsageAgreementRevision") as string;
        return MatchesInstallation(revision, key.GetValue("InstallLocation") as string, Environment.ProcessPath)
            || MatchesInstallation(revision, key.GetValue("ClientLocation") as string, Environment.ProcessPath);
    }

    internal static bool EnsureAccepted()
    {
        if (DesktopPreferences.Read(Key) == Revision) return true;
        try
        {
            using var gate = new Mutex(true, @"Local\AOOSTARController.UsageNotice", out var first);
            if (!first) return false;
            try
            {
                return Decide(DesktopPreferences.Read(Key),
                    () => AcceptedDuringSetup() ? Acknowledged : ShowAsync(false).GetAwaiter().GetResult(),
                    version => DesktopPreferences.Write(Key, version) && DesktopPreferences.Read(Key) == version
                        ? true : throw new IOException("notice-storage"));
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("usage.notice", ex.GetType().Name);
            MessageBox.Show(LocalizerHost.Current.Get("S.Platform.NoticeError"), "AOOSTAR Controller",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    internal static async Task ReviewAsync() => await ShowAsync(true).ConfigureAwait(false);

    private static async Task<string?> ShowAsync(bool review)
    {
        var host = Environment.ProcessPath ?? throw new IOException("host");
        var folder = Path.GetDirectoryName(host)!;
        var path = Path.Combine(folder, DesktopHost.FileName);
        using var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!DesktopHost.Trusted(host, path, image)) throw new InvalidDataException("desktop-integrity");
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(review ? "--release-notes" : "--usage-notice");
        start.ArgumentList.Add("--language=" + LocalizationLanguage.Normalize(LocalizerHost.Current.Current.Name));
        if (DesktopPreferences.IsLight) start.ArgumentList.Add("--light");
        using var dialog = Process.Start(start) ?? throw new IOException("notice-start");
        var reply = await dialog.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await dialog.WaitForExitAsync().ConfigureAwait(false);
        if (dialog.ExitCode != 0) throw new IOException("notice-exit");
        return review ? null : reply.TrimEnd('\r', '\n');
    }
}
