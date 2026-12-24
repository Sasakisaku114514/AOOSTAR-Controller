using System.Globalization;
using System.IO;
using System.Management;
using System.Security.Cryptography;
using System.Text.Json;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Ipc;
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.UI.Services.Diagnostics;

internal sealed record DiagnosticFinding(string Severity, string Cause, string Remedy);

internal sealed record DiagnosticLogTail(string Label, string? FilePath, string? Error, IReadOnlyList<string> Lines);

internal sealed record DiagnosticSnapshot(
    IReadOnlyList<KeyValuePair<string, string>> Deployment,
    IReadOnlyList<KeyValuePair<string, string>> Machine,
    IReadOnlyList<KeyValuePair<string, string>> Dependencies,
    IReadOnlyList<KeyValuePair<string, string>> Services,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<DiagnosticFinding> Findings,
    IReadOnlyList<DiagnosticLogTail> ServiceLogs,
    IReadOnlyList<DiagnosticLogTail> InstallerLogs)
{
    public static DiagnosticSnapshot Empty { get; } = new([], [], [], [], [], [], [], []);
}

internal static class DiagnosticSnapshotCollector
{
    public static DiagnosticSnapshot Collect()
    {
        var deployment = new List<KeyValuePair<string, string>>();
        var machine = new List<KeyValuePair<string, string>>();
        var dependencies = new List<KeyValuePair<string, string>>();
        var services = new List<KeyValuePair<string, string>>();
        var capabilities = new List<string>();
        var findings = new List<DiagnosticFinding>();

        var paths = HostPaths.Default;
        var processDirectory = AppContext.BaseDirectory;
        deployment.Add(new("安装根", paths.InstallRoot));
        deployment.Add(new("数据根", paths.DataRoot));
        deployment.Add(new("进程目录", processDirectory));
        deployment.Add(new("报告目录", DiagnosticReport.DirectoryPath));

        var manifestPath = Path.Combine(paths.InstallRoot, "manifest.json");
        var manifestSigner = ReadManifest(deployment, manifestPath);
        var uiPath = Path.Combine(processDirectory, "AOOSTARController.UI.exe");
        var uiHash = HashFile(uiPath);
        deployment.Add(new("UI 镜像 SHA256", uiHash ?? "文件不存在或不可读"));
        var signature = new WinVerifyTrustVerifier().Verify(uiPath, null);
        deployment.Add(new("UI 签名", DescribeSignature(signature)));
        if (!signature.Verified)
        {
            findings.Add(new("错误", "UI 程序未通过 Windows Authenticode 验证。",
                "从完整的内测安装包重新安装；确认安装器写入的 AOOSTARController 自签名根证书存在，不要使用跳过指纹校验的安装方式。"));
        }
        else if (!string.IsNullOrEmpty(manifestSigner) &&
                 !string.Equals(signature.SignerThumbprint, manifestSigner, StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new("错误", "UI 签名证书与 manifest.signerThumbprint 不一致。",
                "安装文件可能被替换或来自不同构建。删除当前安装后，从同一 Beta 包完整重装。"));
        }

        CollectCapability(deployment, capabilities, findings, uiHash);
        CollectMachine(machine);
        CollectDependencies(paths, processDirectory, dependencies, findings);
        CollectServices(services, findings);
        AddDiskSpace(paths.InstallRoot, paths.DataRoot, deployment, findings);

        return new DiagnosticSnapshot(
            deployment,
            machine,
            dependencies,
            services,
            capabilities,
            findings,
            ReadServiceLogs(paths),
            ReadInstallerLogs(paths.LogDirectory));
    }

    private static string? ReadManifest(
        ICollection<KeyValuePair<string, string>> deployment,
        string manifestPath)
    {
        deployment.Add(new("部署清单", File.Exists(manifestPath) ? manifestPath : "不存在"));
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            var root = document.RootElement;
            deployment.Add(new("部署模式", ReadString(root, "mode")));
            deployment.Add(new("包版本", ReadString(root, "packageVersion")));
            deployment.Add(new("发布通道", ReadString(root, "channel")));
            deployment.Add(new("构建提交", ReadString(root, "head")));
            deployment.Add(new("清单签名者", ReadString(root, "signerThumbprint")));
            return ReadString(root, "signerThumbprint");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            deployment.Add(new("清单解析", "失败：" + ex.GetType().Name));
            return null;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "未知"
            : "未知";

    private static void CollectCapability(
        ICollection<KeyValuePair<string, string>> deployment,
        ICollection<string> capabilities,
        ICollection<DiagnosticFinding> findings,
        string? uiHash)
    {
        var capabilityPath = Path.Combine(HostPaths.Default.InstallRoot, "capability.json");
        var signaturePath = capabilityPath + ".p7s";
        deployment.Add(new("能力配置", File.Exists(capabilityPath) ? capabilityPath : "不存在"));
        deployment.Add(new("能力签名", File.Exists(signaturePath) ? signaturePath : "不存在"));
        deployment.Add(new("能力 SHA256", HashFile(capabilityPath) ?? "不可用"));
        if (!File.Exists(capabilityPath) || !File.Exists(signaturePath))
        {
            findings.Add(new("错误", "capability.json 或 detached 签名缺失，服务会按全部不可用处理。",
                "重新安装完整的 Beta 包；不要只复制 UI 或 capability.json 单文件。"));
            return;
        }

        try
        {
            var context = MachineContextProbe.Read();
            var anchors = new RegistryTrustAnchorSource().Load();
            deployment.Add(new("安装器信任锚", anchors.HasAnchors ? anchors.CertThumbprints.Count + " 项" : anchors.Detail ?? "缺失"));
            var result = CapabilityCatalog.Load(capabilityPath, context, new RegistryTrustAnchorSource());
            foreach (var diagnostic in result.Diagnostics)
            {
                capabilities.Add(diagnostic.Severity + " / " + diagnostic.Code + " / " + diagnostic.Message);
            }

            foreach (var entry in result.Catalog.Entries)
            {
                capabilities.Add(entry.FeatureId + " = " + entry.State + " / " + entry.Level
                    + (string.IsNullOrWhiteSpace(entry.Reason) ? string.Empty : " / " + entry.Reason));
            }

            if (result.Diagnostics.Any(d => d.Severity == CapabilityDiagnosticSeverity.Error))
            {
                findings.Add(new("错误", "能力配置验签、信任锚或平台匹配未通过，功能会保持禁用。",
                    "核对报告中的能力诊断与信任锚；优先完整重装。若是平台不匹配，保持只读并提交报告，不要绕过能力门禁。"));
            }

            if (!string.IsNullOrEmpty(uiHash) && result.Catalog.Trust.ImageSha256.Count > 0 &&
                !result.Catalog.Trust.ImageSha256.Contains(uiHash, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(new("错误", "当前 UI 镜像哈希不在 capability 信任列表中，IPC 握手会失败。",
                    "UI 与 capability 必须来自同一次签名构建。请完整重装，不要混用旧版 UI 和新版配置。"));
            }
        }
        catch (Exception ex)
        {
            capabilities.Add("能力诊断失败：" + ex.GetType().Name + " / " + ex.Message);
            findings.Add(new("错误", "无法完成能力配置的只读核验。",
                "以管理员身份重新生成报告并提交；若持续失败，请从完整 Beta 包重装。"));
        }
    }

    private static void CollectMachine(ICollection<KeyValuePair<string, string>> machine)
    {
        var context = MachineContextProbe.Read();
        machine.Add(new("产品型号", context.Sku ?? "未知"));
        machine.Add(new("BIOS", context.Bios == default ? "未知" : context.Bios.ToString() ?? "未知"));
        machine.Add(new("OS 匹配值", context.OsVersion?.ToString() ?? "未知"));
        machine.Add(new("HVCI", DescribeNullable(context.Hvci)));
        machine.Add(new("SAC", DescribeNullable(context.Sac)));
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\cimv2",
                "SELECT Name,Manufacturer,ProcessorId,Revision,NumberOfCores,MaxClockSpeed FROM Win32_Processor");
            foreach (ManagementObject cpu in searcher.Get())
            {
                using (cpu)
                {
                    machine.Add(new("CPU 名称", Value(cpu, "Name")));
                    machine.Add(new("CPU 厂商", Value(cpu, "Manufacturer")));
                    machine.Add(new("CPU ProcessorId", Value(cpu, "ProcessorId")));
                    machine.Add(new("CPU Revision", Value(cpu, "Revision")));
                    machine.Add(new("CPU 核心", Value(cpu, "NumberOfCores")));
                    machine.Add(new("CPU 标称 MHz", Value(cpu, "MaxClockSpeed")));
                }
            }
        }
        catch (Exception ex)
        {
            machine.Add(new("CPU 信息", "读取失败：" + ex.GetType().Name));
        }
    }

    private static void CollectDependencies(
        HostPaths paths,
        string processDirectory,
        ICollection<KeyValuePair<string, string>> dependencies,
        ICollection<DiagnosticFinding> findings)
    {
        var runtimeFiles = new[]
        {
            "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "PresentationCore.dll",
            "PresentationFramework.dll", "WindowsBase.dll", "wpfgfx_cor3.dll", "D3DCompiler_47_cor3.dll",
        };
        var missingRuntime = runtimeFiles.Where(name => !File.Exists(Path.Combine(processDirectory, name))).ToArray();
        dependencies.Add(new("自包含运行时", missingRuntime.Length == 0 ? "关键文件齐全" : "缺失：" + string.Join(", ", missingRuntime)));
        if (missingRuntime.Length > 0)
        {
            findings.Add(new("错误", "自包含运行时或 WPF 原生文件不完整。",
                "安装包可能损坏或被安全软件部分拦截。关闭可能误报的实时扫描后，从完整 Beta 包重新安装。"));
        }

        var pawnio = ReadService("PawnIO");
        var pawnioDriver = ResolvePawnIoDriverPath();
        var pawnioLibrary = Environment.GetEnvironmentVariable("PAWNIO_LIB_PATH");
        if (string.IsNullOrWhiteSpace(pawnioLibrary))
        {
            pawnioLibrary = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");
        }

        dependencies.Add(new("PawnIO 服务", pawnio ?? "不存在"));
        dependencies.Add(new("PawnIO 驱动", DescribeFile(pawnioDriver)));
        dependencies.Add(new("PawnIOLib", DescribeFile(pawnioLibrary)));
        if (pawnio is null || !pawnio.Contains("Running", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(pawnioDriver) || !File.Exists(pawnioLibrary))
        {
            findings.Add(new("错误", "PawnIO 未安装、未运行或驱动/库文件不完整。",
                "从 PawnIO 官方发布页安装最新版，重启后确认 Get-Service PawnIO 为 Running 且 PawnIO.sys 存在，再重试 AOOSTARController。"));
        }

        var vcruntimeNames = new[] { "vcruntime140.dll", "vcruntime140_1.dll" };
        var missingVcruntime = vcruntimeNames.Where(name =>
            !File.Exists(Path.Combine(processDirectory, name)) &&
            !File.Exists(Path.Combine(Environment.SystemDirectory, name))).ToArray();
        var monoPosix = Path.Combine(processDirectory, "MonoPosixHelper.dll");
        dependencies.Add(new("VC 运行库", missingVcruntime.Length == 0 ? "应用目录或系统目录可用" : "缺失：" + string.Join(", ", missingVcruntime)));
        if (missingVcruntime.Length > 0 && File.Exists(monoPosix))
        {
            findings.Add(new("警告", "MonoPosixHelper.dll 依赖的 VC 运行库缺失，原生调用可能失败。",
                "重新安装包含 VC 运行库的完整 Beta 包；若报告来自旧包，请升级后再判断。"));
        }

        dependencies.Add(new("安装盘剩余空间", AvailableSpace(paths.InstallRoot)));
        dependencies.Add(new("数据盘剩余空间", AvailableSpace(paths.DataRoot)));
    }

    private static void CollectServices(
        ICollection<KeyValuePair<string, string>> services,
        ICollection<DiagnosticFinding> findings)
    {
        foreach (var name in new[] { "AOOSTARControllerAgentService", "AOOSTARControllerGuardian" })
        {
            var description = ReadService(name) ?? "不存在";
            services.Add(new(name, description));
            if (description == "不存在" || !description.Contains("Running", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new("错误", name + " 未处于 Running 状态。",
                    "查看同段的 PathName、StartMode、ExitCode 与安装日志；先确认文件完整和信任链有效，再以管理员身份启动服务。"));
            }
        }
    }

    private static string? ReadService(string name)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\cimv2",
                "SELECT Name,State,StartMode,ExitCode,PathName FROM Win32_Service WHERE Name='" + name + "'");
            foreach (ManagementObject service in searcher.Get())
            {
                using (service)
                {
                    return "State=" + Value(service, "State")
                        + "; StartMode=" + Value(service, "StartMode")
                        + "; ExitCode=" + Value(service, "ExitCode")
                        + "; PathName=" + Value(service, "PathName");
                }
            }
        }
        catch (Exception ex)
        {
            return "读取失败：" + ex.GetType().Name;
        }

        return null;
    }

    private static string Value(ManagementObject item, string property)
    {
        try
        {
            return item[property]?.ToString() ?? "未知";
        }
        catch (Exception)
        {
            return "未知";
        }
    }

    private static void AddDiskSpace(
        string installRoot,
        string dataRoot,
        ICollection<KeyValuePair<string, string>> deployment,
        ICollection<DiagnosticFinding> findings)
    {
        foreach (var (label, root) in new[] { ("安装盘", installRoot), ("数据盘", dataRoot) })
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(root)!);
                deployment.Add(new(label + "可用空间", drive.AvailableFreeSpace.ToString("N0", CultureInfo.InvariantCulture) + " bytes"));
                if (drive.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                {
                    findings.Add(new("错误", label + "剩余空间不足 2 GB，安装或日志写入可能失败。",
                        "清理磁盘空间后重新安装；至少保留 2 GB 可用空间。"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                deployment.Add(new(label + "可用空间", "未知：" + ex.GetType().Name));
            }
        }
    }

    private static IReadOnlyList<DiagnosticLogTail> ReadLogTails(string directory, string pattern, string label)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return new[]
        {
            Directory.EnumerateFiles(directory, pattern)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault(),
        }.Where(path => path is not null).Select(path => ReadTail(label, path!)).ToArray();
    }

    private static IReadOnlyList<DiagnosticLogTail> ReadServiceLogs(HostPaths paths)
    {
        var logs = new List<DiagnosticLogTail>(ReadLogTails(paths.AuditDirectory, "svc-*.log", "服务审计 svc"));
        logs.AddRange(ReadLogTails(paths.AuditDirectory, "guardian-*.log", "Guardian 审计"));
        var runtimeLog = ReadLogTail(paths.LogDirectory, "agent-diagnostics.log", "服务运行日志");
        if (runtimeLog is not null)
        {
            logs.Add(runtimeLog);
        }
        return logs;
    }

    private static DiagnosticLogTail? ReadLogTail(string directory, string fileName, string label)
    {
        var path = Path.Combine(directory, fileName);
        return File.Exists(path) ? ReadTail(label, path) : null;
    }

    private static IReadOnlyList<DiagnosticLogTail> ReadInstallerLogs(string logDirectory)
    {
        var tails = new List<DiagnosticLogTail>();
        foreach (var directory in new[]
                 {
                     logDirectory,
                     Path.Combine(Path.GetTempPath(), "AOOSTARController-logs"),
                 }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            var latest = Directory.EnumerateFiles(directory, "install-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest is not null)
            {
                tails.Add(ReadTail("安装日志", latest));
            }
        }

        return tails;
    }

    private static DiagnosticLogTail ReadTail(string label, string path)
    {
        try
        {
            return new DiagnosticLogTail(label, path, null, File.ReadLines(path).TakeLast(160).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DiagnosticLogTail(label, path, ex.GetType().Name, []);
        }
    }

    private static string? HashFile(string path)
    {
        try
        {
            return File.Exists(path) ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string DescribeFile(string path) => File.Exists(path)
        ? path + " / " + new FileInfo(path).Length.ToString(CultureInfo.InvariantCulture) + " bytes"
        : "不存在：" + path;

    /// <summary>
    /// 解析 PawnIO 驱动的真实路径。PawnIO 2.x 通过 INF 安装到 DriverStore，
    /// 服务 ImagePath 形如 <c>\SystemRoot\System32\DriverStore\FileRepository\pawnio.inf_amd64_xxx\PawnIO.sys</c>；
    /// 只认 <c>System32\drivers</c> 会把"驱动明明在跑"误报成文件缺失（2026-11-25 204 实测）。
    /// </summary>
    private static string ResolvePawnIoDriverPath()
    {
        string? image = null;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            image = key?.GetValue("ImagePath") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // 读不到服务配置时才尝试默认驱动目录。
        }

        return NormalizePawnIoDriverPath(image, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }

    // 与 install_aoostar.ps1 保持一致。注册的文件丢失时，显示原路径，避免误报另一份驱动正常。
    internal static string NormalizePawnIoDriverPath(string? image, string windows)
    {
        if (string.IsNullOrWhiteSpace(image))
            return Path.Combine(windows, @"System32\drivers\PawnIO.sys");

        string path = image.Trim().Trim('"');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];

        foreach (string prefix in new[] { @"\SystemRoot\", @"%SystemRoot%\" })
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return Path.Join(windows, path[prefix.Length..]);
        }
        if (path.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
            return Path.Join(windows, path);

        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
            ? path
            : string.Empty;
    }

    private static string DescribeSignature(AuthenticodeResult signature) => signature.Verified
        ? "Valid; signer=" + (signature.SignerThumbprint ?? "未知")
        : signature.Failure + "; win32=0x" + signature.Win32Error.ToString("X8", CultureInfo.InvariantCulture)
          + "; signer=" + (signature.SignerThumbprint ?? "未知");

    private static string DescribeNullable(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "未知";

    private static string AvailableSpace(string root)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace.ToString("N0", CultureInfo.InvariantCulture) + " bytes";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "未知";
        }
    }
}
