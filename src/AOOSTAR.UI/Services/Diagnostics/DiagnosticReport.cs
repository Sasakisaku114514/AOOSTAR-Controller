using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace AOOSTAR.UI.Services.Diagnostics;

/// <summary>
/// 诊断报告：汇总部署、依赖、能力、服务与界面状态，并给出可执行的处置建议。
/// </summary>
public static class DiagnosticReport
{
    private static readonly object Gate = new();
    private static readonly Regex SecretValue = new(
        @"(?im)\b(password|passwd|pwd|token|secret|api[-_]?key|authorization)\b(\s*[:=]\s*)[^\r\n]+",
        RegexOptions.CultureInvariant);
    private static DateTimeOffset _lastAutoWrite = DateTimeOffset.MinValue;

    /// <summary>报告目录：<c>%LocalAppData%\AOOSTARController\diagnostics</c>。</summary>
    public static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AOOSTARController",
        "diagnostics");

    /// <summary>生成报告并返回文件路径。</summary>
    public static string Write(IReadOnlyList<KeyValuePair<string, string>>? facts, string reason) =>
        Write(facts, reason, DiagnosticSnapshotCollector.Collect());

    internal static string Write(
        IReadOnlyList<KeyValuePair<string, string>>? facts,
        string reason,
        DiagnosticSnapshot snapshot)
    {
        string text = Build(facts, reason, snapshot);
        Directory.CreateDirectory(DirectoryPath);
        string path = Path.Combine(
            DirectoryPath,
            "aoostar-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".txt");
        string temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(text);
            }

            File.Move(temporary, path, overwrite: false);
            return path;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>出错时自动落盘（5 分钟限流）；只有写成功才推进限流时间。</summary>
    public static void TryAutoWrite(Func<IReadOnlyList<KeyValuePair<string, string>>>? facts, string reason)
    {
        lock (Gate)
        {
            if (DateTimeOffset.Now - _lastAutoWrite < TimeSpan.FromMinutes(5))
            {
                return;
            }
        }

        try
        {
            _ = Write(facts?.Invoke(), reason);
            lock (Gate)
            {
                _lastAutoWrite = DateTimeOffset.Now;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine("diagnostic-report-failed:" + ex.GetType().Name);
        }
    }

    /// <summary>把报告正文拼出来。</summary>
    public static string Build(IReadOnlyList<KeyValuePair<string, string>>? facts, string reason) =>
        Build(facts, reason, DiagnosticSnapshotCollector.Collect());

    internal static string Build(
        IReadOnlyList<KeyValuePair<string, string>>? facts,
        string reason,
        DiagnosticSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sb = new StringBuilder(20 * 1024);
        sb.AppendLine("AOOSTARController 诊断报告");
        sb.AppendLine("==============");
        sb.AppendLine("生成时间：" + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        sb.AppendLine("生成原因：" + reason);
        sb.AppendLine();

        AppendEnvironment(sb);
        AppendFacts(sb, facts);
        AppendSection(sb, "[3] 部署与机型", snapshot.Deployment.Concat(snapshot.Machine));
        AppendSection(sb, "[4] 依赖与服务", snapshot.Dependencies.Concat(snapshot.Services));
        AppendSection(sb, "[5] 能力与信任链", snapshot.Capabilities.Select(line => new KeyValuePair<string, string>(string.Empty, line)));
        AppendFindings(sb, snapshot.Findings, facts);
        AppendLogs(sb);
        AppendServiceAudit(sb, snapshot.ServiceLogs);
        AppendInstallerLogs(sb, snapshot.InstallerLogs);

        sb.AppendLine();
        sb.AppendLine("（完）");
        return RedactSecrets(sb.ToString());
    }

    private static void AppendEnvironment(StringBuilder sb)
    {
        sb.AppendLine("[1] 程序与系统");
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
            ?? "unknown";
        AppendValue(sb, "版本", version);
        AppendValue(sb, "进程", Environment.Is64BitProcess ? "x64" : "x86");
        AppendValue(sb, "运行时长", DescribeUptime());
        AppendValue(sb, "操作系统", Environment.OSVersion.VersionString);
        AppendValue(sb, "系统架构", System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString());
        AppendValue(sb, "CPU 逻辑核", Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture));
        AppendValue(sb, "内存总量", DescribeTotalMemory());
        AppendValue(sb, ".NET", Environment.Version.ToString());
        sb.AppendLine();
    }

    private static void AppendFacts(StringBuilder sb, IReadOnlyList<KeyValuePair<string, string>>? facts)
    {
        sb.AppendLine("[2] 运行期状态");
        if (facts is null || facts.Count == 0)
        {
            sb.AppendLine("  （调用方未提供）");
            sb.AppendLine();
            return;
        }

        foreach (var (key, value) in facts)
        {
            AppendValue(sb, key, value);
        }

        sb.AppendLine();
    }

    private static void AppendSection(
        StringBuilder sb,
        string title,
        IEnumerable<KeyValuePair<string, string>> values)
    {
        sb.AppendLine(title);
        var rows = values.ToArray();
        if (rows.Length == 0)
        {
            sb.AppendLine("  （无记录）");
        }
        else
        {
            foreach (var (key, value) in rows)
            {
                if (string.IsNullOrEmpty(key))
                {
                    sb.AppendLine("  " + value);
                }
                else
                {
                    AppendValue(sb, key, value);
                }
            }
        }

        sb.AppendLine();
    }

    private static void AppendFindings(
        StringBuilder sb,
        IReadOnlyList<DiagnosticFinding> findings,
        IReadOnlyList<KeyValuePair<string, string>>? facts)
    {
        sb.AppendLine("[6] 判断与解决办法");
        if (findings.Count == 0)
        {
            sb.AppendLine("  未发现安装、依赖或服务阻断项。未实测机型的硬件写入仍默认关闭。");
        }
        else
        {
            for (int i = 0; i < findings.Count; i++)
            {
                var finding = findings[i];
                sb.AppendLine("  [" + (i + 1).ToString(CultureInfo.InvariantCulture) + "] " + finding.Severity);
                sb.AppendLine("    原因：" + finding.Cause);
                sb.AppendLine("    处理：" + finding.Remedy);
            }
        }

        var profile = facts?.FirstOrDefault(pair => pair.Key == "解析机型 / CPU").Value;
        if (profile?.Contains("8945HS", StringComparison.OrdinalIgnoreCase) == true ||
            profile?.Contains("其他", StringComparison.Ordinal) == true)
        {
            sb.AppendLine("  提示：当前选择的是尚未完成硬件写入实测的机型/CPU。读数和软件功能可继续使用；硬件写入会保持关闭（包括风扇手动、回退与功耗档位），直到该机型完成只读测量与适配。");
            sb.AppendLine("  处理：保留并提交本报告，记录产品型号、BIOS、CPU Revision 与能力诊断；不要手动打开 SMU 写开关。");
        }

        sb.AppendLine();
    }

    private static void AppendLogs(StringBuilder sb)
    {
        sb.AppendLine("[7] 界面事件（最近 500 条，含失败原因）");
        var entries = UiLog.Snapshot(500);
        if (entries.Count == 0)
        {
            sb.AppendLine("  （无记录）");
        }
        else
        {
            foreach (var entry in entries)
            {
                sb.AppendLine("  " + entry.ToLine());
            }
        }

        sb.AppendLine();
    }

    private static void AppendServiceAudit(StringBuilder sb, IReadOnlyList<DiagnosticLogTail> tails)
    {
        sb.AppendLine("[8] 服务端审计尾部（svc 与 guardian 分开读取）");
        if (tails.Count == 0)
        {
            sb.AppendLine("  （没有可读的 svc/guardian 审计文件）");
        }
        else
        {
            AppendTails(sb, tails);
        }

        sb.AppendLine();
    }

    private static void AppendInstallerLogs(StringBuilder sb, IReadOnlyList<DiagnosticLogTail> tails)
    {
        sb.AppendLine("[9] 安装器证据（最新 install 日志尾部）");
        if (tails.Count == 0)
        {
            sb.AppendLine("  （没有安装日志）");
        }
        else
        {
            AppendTails(sb, tails);
        }

        sb.AppendLine();
    }

    private static void AppendTails(StringBuilder sb, IReadOnlyList<DiagnosticLogTail> tails)
    {
        foreach (var tail in tails)
        {
            sb.AppendLine("  " + tail.Label + "：" + (tail.FilePath ?? "未知文件"));
            if (tail.Error is not null)
            {
                sb.AppendLine("    读取失败：" + tail.Error + "（可尝试以管理员身份重新生成）");
                continue;
            }

            foreach (var line in tail.Lines)
            {
                sb.AppendLine("    " + line);
            }
        }
    }

    private static void AppendValue(StringBuilder sb, string key, string value) =>
        sb.AppendLine("  " + key + " : " + value);

    private static string RedactSecrets(string text) => SecretValue.Replace(
        text,
        match => match.Groups[1].Value + match.Groups[2].Value + "[REDACTED]");

    private static string DescribeUptime()
    {
        var span = TimeSpan.FromMilliseconds(Environment.TickCount64);
        return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours} 小时 {span.Minutes} 分");
    }

    private static string DescribeTotalMemory()
    {
        try
        {
            long bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return (bytes / (1024.0 * 1024 * 1024)).ToString("F1", CultureInfo.InvariantCulture) + " GB";
        }
        catch (NotSupportedException)
        {
            return "未知";
        }
    }
}
