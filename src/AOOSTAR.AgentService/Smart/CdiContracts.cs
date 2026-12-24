namespace AOOSTAR.AgentService.Smart;

/// <summary>
/// SMART 属性表里的一行（SDS 2026-11-24-smart-attr-table §1）。
/// </summary>
/// <remarks>
/// 来自 CDI 报告 <c>-- S.M.A.R.T. --</c> 段（<c>0D 000000000019 Unsafe Shutdowns</c> 格式）。
/// <see cref="CdiDiskInfo.UnsafeShutdowns"/>/<see cref="CdiDiskInfo.MediaErrors"/> 仍单独存在：
/// 它们是 UI 已经消费的结论层字段，本类型是"完整属性表"的承载，两者并行不悖。
/// </remarks>
/// <param name="Id">属性 ID（两位十六进制大写，如 <c>0D</c>）。</param>
/// <param name="Name">属性名（CDI 原文 Trim，不翻译）。</param>
/// <param name="RawValue">
/// 原始值的<b>十进制</b>形式。RawValues(6) 是 12 位 hex，NVMe 语义下即原始数值
/// （0x2E2=738 与汇总行 Power On Hours 一致，已实证）；十进制换算只在解析层做一次，
/// UI 与协议层都只做显示。
/// </param>
public sealed record CdiSmartAttribute(string Id, string Name, long RawValue);

/// <summary>
/// 一块盘在 CrystalDiskInfo 落盘文本里的一块盘记录（SDS §3.3 的解析产物）。
/// </summary>
/// <remarks>
/// <para>
/// <b>全部字段可 <c>null</c></b>：CDI 的输出随盘型（NVMe/SATA/USB 桥接）、语言、版本变化，
/// 缺行是常态而不是异常。用 <c>null</c> 表达"这一行不存在"，<b>不得</b>用 0 顶替——
/// 0 小时通电时间与"没读到"在界面上是两句完全不同的话。
/// </para>
/// <para>
/// <b>它是解析器与 Runner 之间的唯一契约</b>：解析器不认识 IPC、不认识进程；Runner 不认识文本格式。
/// 两侧唯一的共同知识就是本类型（字段名与 SDS §3.1 的 <c>detail</c> 一一对应，
/// 只多出 <see cref="LifeRemainingPercent"/>&#32;这种"由健康状态衍生"的可空字段）。
/// </para>
/// </remarks>
/// <param name="Model">型号（原样 Trim）。</param>
/// <param name="Firmware">固件版本。</param>
/// <param name="Serial">序列号（桥接盘常缺失）。</param>
/// <param name="Interface">接口类型（<c>NVM Express</c> / <c>Serial ATA</c> …）。</param>
/// <param name="PowerOnHours">通电时间（小时）。</param>
/// <param name="PowerCycles">通电次数。</param>
/// <param name="HostReadBytes">主机读取总量（<b>字节</b>，单位换算已在解析器完成）。</param>
/// <param name="HostWrittenBytes">主机写入总量（字节）。</param>
/// <param name="TemperatureCelsius">主温度（℃，多温度行取无 Sensor 字样的那一行）。</param>
/// <param name="HealthLabel">健康状态文本（CDI 原文，不翻译）。</param>
/// <param name="HealthPercent">健康状态百分比；纯文本健康态时为 <c>null</c>。</param>
/// <param name="LifeRemainingPercent">
/// 寿命剩余百分比（v0.3 N3）：只有解析出百分比时才非空；当前与 <paramref name="HealthPercent"/> 同源，
/// 但<b>语义不同</b>——UI 写 <c>PercentageUsed = 100 − lifeRemainingPercent</c>。
/// </param>
/// <param name="UnsafeShutdowns">不安全关机次数（SMART 属性表 0D；无属性表时 <c>null</c>）。</param>
/// <param name="MediaErrors">介质与数据完整性错误（SMART 属性表 0E；无属性表时 <c>null</c>）。</param>
/// <param name="Attributes">
/// 完整 SMART 属性表（SDS 2026-11-24-smart-attr-table §1）。报告里没有 S.M.A.R.T. 段时为
/// <c>null</c>（而不是空数组：空数组是"读到了但一行都没有"，null 是"没有这张表"，两句不同的话）。
/// </param>
public sealed record CdiDiskInfo(
    string? Model,
    string? Firmware,
    string? Serial,
    string? Interface,
    long? PowerOnHours,
    long? PowerCycles,
    long? HostReadBytes,
    long? HostWrittenBytes,
    double? TemperatureCelsius,
    string? HealthLabel,
    int? HealthPercent,
    int? LifeRemainingPercent,
    long? UnsafeShutdowns = null,
    long? MediaErrors = null,
    IReadOnlyList<CdiSmartAttribute>? Attributes = null,
    // 2026-12-01：当前链路速率（CDI「传输模式」原样字符串；老报告没有这一项时为 null）。
    string? TransferMode = null);

/// <summary>
/// CrystalDiskInfo 落盘文本的解析器（SDS §3.3，纯函数）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是接口而不是直接调静态类</b>：Runner 的用例（single-flight、8 s 超时、文件句柄重试、
/// 陈旧文件清理）<b>一条都不该真起 CDI 进程</b>——真起一次要 1–3 s、要真实盘、还要
/// <c>%ProgramData%</c> 写权限，会让"超时分支"这类用例变成偶发红。把解析封成接口之后，
/// Runner 的测试注入一个假解析器，格式正确性则由解析器自己的单测（真实样本 fixture）负责。
/// </para>
/// <para>
/// <b>入参是文件字节，不是字符串</b>：编码探测（BOM → 严格 UTF-8 → GBK 936，SDS §3.3）
/// 必须发生在解析器内部——它要用"哪种解码能成功"来决定编码，任何在上游把字节解成字符串的
/// 做法都会先把非 UTF-8 样本毁掉（
/// <c>Encoding.UTF8.GetString</c> 不抛，它会静默产出 U+FFFD）。
/// </para>
/// </remarks>
public interface ICdiParser
{
    /// <summary>把 <c>DiskInfo.txt</c> 的原始字节解析成盘的列表（解析不出任何盘时返回空集合，不抛）。</summary>
    /// <param name="text">文件字节（含可能的 BOM）。</param>
    IReadOnlyList<CdiDiskInfo> Parse(byte[] text);

    /// <summary>
    /// 按 SDS §3.2 的置信度分级匹配一块盘。
    /// </summary>
    /// <param name="disks">解析出的全部盘。</param>
    /// <param name="serial">请求的序列号（首选）。</param>
    /// <param name="model">请求的型号（次选）。</param>
    /// <returns>
    /// 命中的盘与"是否由 SN 精确匹配得出"。<see cref="CdiDiskInfo"/> 为 <c>null</c> = 全不中
    /// （调用方回 <c>CdiNoMatch</c>）。Model 前缀命中时 <c>SerialMatched=false</c>。
    /// </returns>
    (CdiDiskInfo? Disk, bool SerialMatched) Match(IReadOnlyList<CdiDiskInfo> disks, string? serial, string? model);
}

/// <summary>外部 CDI 进程一次运行的结局（SDS §3.2 第 2–3 步）。</summary>
public enum CdiProcessOutcome
{
    /// <summary>进程在超时内退出（退出码本身不参与判定：CDI 的 <c>/CopyExit</c> 常回非 0）。</summary>
    Exited = 0,

    /// <summary>超过上限仍未退出，已被强杀（含子进程树）。</summary>
    TimedOut = 1,

    /// <summary>进程起不来（文件缺失 / 权限 / 安全策略拦截）。</summary>
    LaunchFailed = 2,
}

/// <summary>外部 CDI 进程一次运行的结果。</summary>
/// <param name="Outcome">结局。</param>
/// <param name="ExitCode">退出码（<see cref="CdiProcessOutcome.Exited"/> 以外的情形无意义）。</param>
/// <param name="Failure">失败标识（进审计，不含路径里的用户名等可变部分）；成功时为 <c>null</c>。</param>
public sealed record CdiProcessRunResult(CdiProcessOutcome Outcome, int ExitCode, string? Failure = null)
{
    /// <summary>正常退出。</summary>
    public static CdiProcessRunResult Exited(int exitCode) => new(CdiProcessOutcome.Exited, exitCode);

    /// <summary>超时（已强杀）。</summary>
    public static CdiProcessRunResult TimedOut(int exitCode = -1) => new(CdiProcessOutcome.TimedOut, exitCode, "timeout");

    /// <summary>起不来，或进程结束后未能可靠清理计划任务/运行文件。</summary>
    public static CdiProcessRunResult LaunchFailed(string reason) => new(CdiProcessOutcome.LaunchFailed, -1, reason);

    /// <summary>
    /// 清理失败。沿用 <see cref="CdiProcessOutcome.LaunchFailed"/>，让调用方 fail-closed，
    /// 不把可能残留的 SYSTEM 进程/任务或旧输出误当成一次成功运行。
    /// </summary>
    public static CdiProcessRunResult CleanupFailed(string reason) =>
        new(CdiProcessOutcome.LaunchFailed, -1, "cleanup-failed:" + reason);
}

/// <summary>
/// 启动一个外部进程并等它退出（<b>带超时强杀</b>）。
/// </summary>
/// <remarks>
/// <b>为什么把它抽成接口</b>：Runner 的一半用例是"超时 → 强杀 → 回 CdiTimeout"与
/// "起不来 → 回 CdiMissing"。真起进程来测这两条要么等 8 s（拖慢全量测试），
/// 要么依赖本机装没装某个 exe（结果随机器而变）。抽出来之后用例只验证<b>编排</b>：
/// 收到 <see cref="CdiProcessOutcome.TimedOut"/> 时有没有回对错误码、有没有留下审计。
/// 真正的 <c>Process.Kill(entireProcessTree: true)</c> 与句柄释放由实现类负责，且只有一条直线路径。
/// </remarks>
public interface ICdiProcessLauncher
{
    /// <summary>同步语义：启动、等待（至多 <paramref name="timeout"/>）、必要时强杀。</summary>
    /// <param name="executablePath">可执行文件绝对路径。</param>
    /// <param name="arguments">命令行参数（<c>/CopyExit</c>）。</param>
    /// <param name="workingDirectory">工作目录（= cdi 运行目录，DiskInfo.txt 落在这里）。</param>
    /// <param name="timeout">等待上限；超时后强杀整棵进程树。</param>
    /// <param name="ct">取消（服务停止）；取消时同样强杀，但以取消形式上抛。</param>
    Task<CdiProcessRunResult> RunAsync(
        string executablePath,
        string arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct);
}
