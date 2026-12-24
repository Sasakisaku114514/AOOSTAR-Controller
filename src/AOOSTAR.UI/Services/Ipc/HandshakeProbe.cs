using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// <c>handshake=&lt;json 路径&gt;</c>：只做一次"连接 + 握手 + 一次 <c>sense.read</c>"，把结论写进
/// JSON 后退出（安装器装后自检用）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：安装器的 <c>post-install-verify</c> 只证明"服务在跑"。V0.4.7 事故里服务
/// Running、安装器报 <c>ok</c>，UI 却一条数据都读不到——真正的判据是 hello 第 6 步
/// （<c>image-hash-not-in-anchor</c>），只有走一次真实协议才能看见。
/// </para>
/// <para>
/// <b>为什么只读、且不调 <see cref="AgentIpcClient.Start"/></b>：这是安装器在用户机器上跑的探针，
/// 任何写硬件的动作都不该由"自检"触发；<c>Start()</c> 会拉起后台重连循环，进程退出路径变成
/// "谁先关谁"的竞态。<see cref="AgentIpcClient.ConnectOnceAsync"/> 注释已写明它是"测试与诊断用"。
/// </para>
/// <para>
/// <b>为什么读步要过 <see cref="AgentSensorSnapshotSource"/></b>：要验证的是"UI 的真实路径能不能
/// 取到数"，裸发 <c>sense.read</c> 等于绕开被测对象自测（它自己会判三态、解 DTO）。
/// </para>
/// <para>
/// <b>为什么任何异常都写 JSON</b>：退出码会被 WPF 的启动流程吞掉一层（见 App.xaml.cs 的
/// <c>Environment.ExitCode</c> 注释），安装器必须拿文件内容当判据；没有 JSON 的退出对现场毫无信息。
/// </para>
/// </remarks>
internal static class HandshakeProbe
{
    /// <summary>握手与读取都成功。</summary>
    internal const int ExitOk = 0;

    /// <summary>握手被拒 或 读取失败（任一失败即整体失败）。</summary>
    internal const int ExitFailed = 1;

    /// <summary>探针自身异常（含报告写不出来）——与"服务拒绝"必须能区分。</summary>
    internal const int ExitProbeError = 2;

    /// <summary>报告的序列化配置：小驼峰 + 中文原样输出（报告会被贴进安装日志）。</summary>
    private static readonly JsonSerializerOptions ReportOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 跑一次探针并落盘。
    /// </summary>
    /// <param name="connect">握手：一次连接 + hello。返回 <c>false</c> 表示被拒。</param>
    /// <param name="lastFailure">
    /// 失败原话的来源（生产传 <c>() =&gt; client.LastFailure</c>）。
    /// <see cref="IAgentChannel"/> 没有这个属性，所以由调用方以委托给出；用例断言的是其中的<b>键名</b>
    /// （<c>S.Error.Unauthorized</c>），不是渲染文案。
    /// </param>
    /// <param name="read">只读通道（同一个 <see cref="AgentIpcClient"/>）。</param>
    /// <param name="path">报告路径（父目录不存在时自动创建）。</param>
    /// <param name="lastFailureCode">可选的稳定失败码；生产客户端直接提供，避免从本地化文案反推。</param>
    /// <returns>0 = 握手与读取都成功；1 = 任一失败；2 = 探针自身异常（含报告写不出来）。</returns>
    internal static async Task<int> RunAsync(
        Func<CancellationToken, Task<bool>> connect,
        Func<string?> lastFailure,
        IAgentChannel read,
        string path,
        Func<string?>? lastFailureCode = null)
    {
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(lastFailure);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var helloOk = false;
        var readOk = false;
        string? code = null;
        string? error = null;
        int exitCode;

        try
        {
            helloOk = await connect(CancellationToken.None).ConfigureAwait(false);
            if (!helloOk)
            {
                error = lastFailure();
                code = lastFailureCode?.Invoke() ?? ExtractKey(error);
                exitCode = ExitFailed;
            }
            else
            {
                var result = await new AgentSensorSnapshotSource(read)
                    .ReadAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                readOk = result.IsOk;
                exitCode = readOk ? ExitOk : ExitFailed;

                if (!readOk)
                {
                    // 传输层有原话（服务端拒绝 / 断连）时以它为准：那是现场最需要的一行。
                    // 没有才退回数据源给出的三态事实（已解析过的键或原文）。
                    error = lastFailure() is { Length: > 0 } transport ? transport : result.Failure.LogText;
                    code = result.Failure.Kind == UiFailureKind.Key ? result.Failure.Value : ExtractKey(error);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            exitCode = ExitProbeError;
            error = ex.GetType().Name + ": " + ex.Message;
            code = null;
        }

        var report = new HandshakeReport(
            DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            helloOk,
            readOk,
            code,
            error);

        return WriteReport(path, report) ? exitCode : ExitProbeError;
    }

    /// <summary>
    /// 从失败原话里取出资源键名（形如 <c>S.Error.Unauthorized</c>）。
    /// </summary>
    /// <remarks>
    /// <c>LastFailure</c> 是人读串（"握手被拒绝：S.Error.Unauthorized"），键名是其中唯一稳定的部分：
    /// 渲染文案会随语言变，键名不会。取不到就留 <c>null</c>——报告的 <c>error</c> 字段仍有原文，
    /// 不能为了"字段看起来完整"编一个键出来。
    /// </remarks>
    private static string? ExtractKey(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = Regex.Match(text, @"S\.[A-Za-z0-9_.]+", RegexOptions.CultureInvariant);
        return match.Success ? match.Value.TrimEnd('.') : null;
    }

    private static bool WriteReport(string path, HandshakeReport report)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // UTF-8 无 BOM：这份文件给脚本与人工 diff 用，BOM 只会添乱（与 IpcProbe 同口径）。
            File.WriteAllText(
                path,
                JsonSerializer.Serialize(report, ReportOptions),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 写不出来（路径不可写是现场最常见的环境问题）：进程按探针自身异常退出，
            // 细节进调试输出——没有文件可写时，往"要写的文件"里记错误是循环依赖。
            Debug.WriteLine("handshake 写报告失败：" + ex.GetType().Name + ": " + ex.Message); // i18n:ignore 仅 Debug 诊断串，不进界面
            return false;
        }
    }

    /// <summary>落盘结构。<c>code</c> 可为空；<c>error</c> 带失败原话。</summary>
    private sealed record HandshakeReport(string Ts, bool HelloOk, bool ReadOk, string? Code, string? Error);
}
